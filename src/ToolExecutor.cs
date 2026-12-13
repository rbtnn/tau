// ---------------------------------------------------------------------------
//  tau - コンソール上で動く AI エージェント
//
//  agentweb (Web UI 版) とは独立した実装です。
//  コードは agentweb を参考にしていますが、共通化はしていません。
//  HTTP サーバ / Web UI を持たず、標準入出力だけで対話します。
//
//  ビルド: csc.exe /nologo /out:tau.exe src\*.cs
// ---------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Tau
{
    // =======================================================================
    //  ツール実行 (Function Calling)
    // =======================================================================
    static class ToolExecutor
    {
        const int MAX_OUTPUT = 32000;   // ツール結果として LLM に返す最大文字数

        // curl の結果はもっと小さく抑える。
        //
        // HTTP の応答は HTML 全体などで数万文字になることが多く、
        // そのまま返すと 1 回でコンテキストを大きく消費する。
        // 必要な部分は利用者が headers などで絞るか、shell で
        // grep してから渡す。
        const int MAX_CURL_OUTPUT = 8000;

        internal static int MaxOutputForTests { get { return MAX_OUTPUT; } }

        // read_document が 1 回で返す文字数。MAX_OUTPUT より小さくして、
        // JSON 全体(キー・エスケープ)を含めてもコンテキストに収める。
        const int CHUNK_SIZE = 16000;

        internal static int ChunkSizeForTests { get { return CHUNK_SIZE; } }

        static object Get(Dictionary<string, object> d, string key)
        {
            if (d != null && d.ContainsKey(key)) return d[key];
            return null;
        }

        internal static string NormalizeNamePublic(string name) { return NormalizeName(name); }

        static string NormalizeName(string name)
        {
            if (name == null) return "";
            switch (name.Trim().ToLowerInvariant())
            {
                case "shell":
                case "cmd":
                case "execute":
                case "run":
                case "exec":
                case "run_command":
                case "execute_command":
                case "command":
                    return "shell";
                case "read_file":
                case "read":
                case "cat":
                case "readfile":
                    return "read_file";
                case "write_file":
                case "write":
                case "writefile":
                    return "write_file";
                case "edit":
                case "edit_file":
                case "replace":
                case "str_replace":
                    return "edit";
                case "list_dir":
                case "ls":
                case "dir":
                case "list_directory":
                case "listdir":
                    return "list_dir";
                case "curl":
                case "http_request":
                case "http":
                case "fetch":
                    return "curl";
                // 形式ごとの読み取りは、それぞれ別のツールとして扱う。
                case "read_pdf":
                case "pdf":
                    return "read_pdf";
                case "read_docx":
                case "docx":
                case "word":
                    return "read_docx";
                case "read_xlsx":
                case "xlsx":
                case "excel":
                    return "read_xlsx";
                // 旧名。拡張子で振り分ける。
                case "read_document":
                case "document":
                case "extract_text":
                    return "read_document";
                default:
                    return name;
            }
        }

        // プロキシが function.name を返さない場合に、引数の形からツール名を推定する
        public static string InferName(Dictionary<string, object> fn, string argsJson)
        {
            if (fn != null && fn.ContainsKey("name"))
            {
                string nm = Json.AsString(fn["name"]);
                if (nm != null && nm.Trim().Length > 0) return NormalizeName(nm);
            }
            Dictionary<string, object> args = null;
            try { args = Json.Parse(argsJson) as Dictionary<string, object>; }
            catch { }
            if (args == null) args = new();

            if (args.ContainsKey("cmd")) return "shell";
            if (args.ContainsKey("content") && args.ContainsKey("path")) return "write_file";
            if (args.ContainsKey("pattern")) return "list_dir";
            if (args.ContainsKey("url")) return "curl";

            if (args.ContainsKey("path"))
            {
                // 拡張子から読み取りツールを選ぶ。sheet は Excel の印。
                string path = Json.AsString(args["path"]);
                string ext = Path.GetExtension(path ?? "").ToLowerInvariant();

                string byExt = ToolForExtension(ext);
                if (byExt != null) return byExt;

                // 拡張子が無い/分からないときは sheet の有無で判断する
                if (args.ContainsKey("sheet")) return "read_xlsx";
                return "read_file";
            }
            return "shell";
        }

        public static string Execute(string name, string argsJson, Config cfg)
        {
            Dictionary<string, object> args = null;
            try { args = Json.Parse(argsJson) as Dictionary<string, object>; }
            catch { }
            if (args == null) args = new();

            if (name == null || name.Trim().Length == 0) name = InferName(null, argsJson);
            name = NormalizeName(name);

            switch (name)
            {
                case "shell":
                    return Shell(Json.AsString(Get(args, "cmd")), cfg.ToolTimeoutSec, cfg);
                case "read_file":
                    return ReadFile(Json.AsString(Get(args, "path")));
                case "write_file":
                    return WriteFile(Json.AsString(Get(args, "path")), Json.AsString(Get(args, "content")));
                case "edit":
                    return EditFile(Json.AsString(Get(args, "path")),
                                    Json.AsString(Get(args, "oldText")),
                                    Json.AsString(Get(args, "newText")));
                // list_dir と curl は既定では使えない(設定 extraTools)。
                // shell で代用できるので、モデルには送っていない。
                case "list_dir":
                    if (!ListDirEnabled(cfg)) return ExtraDisabled("list_dir", "ls or dir");
                    return ListDir(Json.AsString(Get(args, "path")), Json.AsString(Get(args, "pattern")));
                case "curl":
                    if (!CurlEnabled(cfg)) return ExtraDisabled("curl", "the curl command");
                    return Curl(cfg, Json.AsString(Get(args, "url")),
                        Json.AsString(Get(args, "method")),
                        args.ContainsKey("headers") ? args["headers"] : null,
                        Json.AsString(Get(args, "body")));
                // 形式ごとの読み取り。拡張子が合わなければエラーにする。
                case "read_pdf":
                    if (cfg != null && !cfg.PdfTool)
                        return Err("read_pdf is not available. To read a PDF,"
                            + " run \"$TAU_EXE\" --pdf2text <file.pdf> with the"
                            + " shell tool (TAU_EXE holds the path of this program).");
                    return ReadTyped("pdf", ".pdf", Json.AsString(Get(args, "path")),
                        null, 0, Json.AsInt(Get(args, "offset")));
                case "read_docx":
                    if (!OfficeEnabled(cfg)) return OfficeDisabled("read_docx");
                    return ReadTyped("word", ".docx", Json.AsString(Get(args, "path")),
                        null, 0, Json.AsInt(Get(args, "offset")));
                case "read_xlsx":
                    if (!OfficeEnabled(cfg)) return OfficeDisabled("read_xlsx");
                    return ReadTyped("excel", ".xlsx", Json.AsString(Get(args, "path")),
                        Json.AsString(Get(args, "sheet")),
                        Json.AsInt(Get(args, "maxRows")),
                        Json.AsInt(Get(args, "offset")));

                // 旧名。互換のため残す(モデルには送らない)。
                case "read_document":
                    return ReadDocument(Json.AsString(Get(args, "path")),
                        Json.AsString(Get(args, "sheet")),
                        Json.AsInt(Get(args, "maxRows")),
                        Json.AsInt(Get(args, "offset")),
                        Json.AsInt(Get(args, "limit")));
                // メモリのツール。実装は残してあるが、既定では使えない
                // (設定 memoryTools で有効にする)。モデルには送っていないので、
                // 呼ばれた場合はエラーにして、無効であることを伝える。
                case "memory_read":
                    if (!MemoryEnabled(cfg)) return MemoryDisabled();
                    return MemoryRead(cfg);
                case "memory_write":
                    if (!MemoryEnabled(cfg)) return MemoryDisabled();
                    return MemoryWrite(Json.AsString(Get(args, "text")), cfg);
                case "memory_append":
                    if (!MemoryEnabled(cfg)) return MemoryDisabled();
                    return MemoryAppend(Json.AsString(Get(args, "text")), cfg);
                case "memory_clear":
                    if (!MemoryEnabled(cfg)) return MemoryDisabled();
                    return MemoryClear(cfg);
                default:
                    return Err("unknown tool: " + name
                        + " (available: shell/read_file/write_file/read_document)");
            }
        }

        // read_docx / read_xlsx をツールとして使えるか。
        static bool OfficeEnabled(Config cfg)
        {
            return cfg != null && cfg.OfficeTools;
        }

        static string OfficeDisabled(string name)
        {
            return Err(name + " is turned off. To read Word and Excel files,"
                + " enable officeTools in the settings"
                + " (`tau --config set officeTools true`)."
                + " PDF files can still be read with read_pdf.");
        }

        // list_dir / curl をツールとして使えるか。
        static bool ExtraEnabled(Config cfg)
        {
            return cfg != null && cfg.ExtraTools;
        }

        // curl は extraTools か curlTool のどちらでも有効になる。
        static bool CurlEnabled(Config cfg)
        {
            return cfg != null && (cfg.ExtraTools || cfg.CurlTool);
        }

        // list_dir は extraTools か listDirTool のどちらでも有効になる。
        static bool ListDirEnabled(Config cfg)
        {
            return cfg != null && (cfg.ExtraTools || cfg.ListDirTool);
        }

        static string ExtraDisabled(string name, string alternative)
        {
            return Err(name + " is turned off; use shell with " + alternative
                + " instead. To enable the tool, set extraTools in the settings"
                + " (`tau --config set extraTools true`).");
        }

        // メモリをツールとして使えるか。
        static bool MemoryEnabled(Config cfg)
        {
            return cfg != null && cfg.MemoryTools;
        }

        static string MemoryDisabled()
        {
            return Err("the memory tools are turned off."
                + " The memory is included in the system prompt, so you can already"
                + " read it; to write to it, enable memoryTools in the settings"
                + " (`tau --config set memoryTools true`).");
        }

        // ---------------- ツール定義 ----------------

        static Dictionary<string, object> Func(string name, string desc,
                                               string[] required, string[][] props)
        {
            Dictionary<string, object> f = new();
            f["name"] = name;
            f["description"] = desc;

            Dictionary<string, object> params_ = new();
            params_["type"] = "object";
            Dictionary<string, object> p = new();
            for (int i = 0; i < props.Length; i++)
            {
                Dictionary<string, object> d = new();
                d["type"] = props[i][1];
                d["description"] = props[i][2];
                p[props[i][0]] = d;
            }
            params_["properties"] = p;
            params_["required"] = new List<object>(required);
            f["parameters"] = params_;

            Dictionary<string, object> tool = new();
            tool["type"] = "function";
            tool["function"] = f;
            return tool;
        }

        // 引数なし版。メモリツールは含めない(既定)。
        public static List<object> Definitions()
        {
            return Definitions(null);
        }

        // モデルに送るツールの一覧。
        //
        // メモリツールは cfg.MemoryTools が true のときだけ含める。
        // 4 つの定義で毎回 600 文字ほど増えるため、既定では送らない。
        // メモリの内容はシステムプロンプトに含まれるので参照はできる。
        public static List<object> Definitions(Config cfg)
        {
            List<object> tools = new();

            tools.Add(Func("shell",
                "Run a shell command; returns stdout, stderr and the exit code."
                + " Use it for file and directory operations and running programs."
                + " You can chain steps in one command (&&, ;, or a heredoc)"
                + " instead of calling this repeatedly.",
                new string[] { "cmd" },
                new string[][] {
                    new string[] { "cmd", "string", "Command line to run (e.g. dir /b)" }
                }));

            tools.Add(Func("read_file",
                "Read the contents of a file as text.",
                new string[] { "path" },
                new string[][] {
                    new string[] { "path", "string", "Path of the file to read" }
                }));

            tools.Add(Func("write_file",
                "Write text to the given path, overwriting any existing file.",
                new string[] { "path", "content" },
                new string[][] {
                    new string[] { "path", "string", "Path of the file to write" },
                    new string[] { "content", "string", "Text to write" }
                }));

            // 一部だけを置き換える。write_file で全体を送り直すより
            // トークンが少なく、関係ない箇所を壊す危険もない。
            tools.Add(Func("edit",
                "Replace one exact occurrence of oldText in a file."
                + " oldText must match exactly once; include surrounding text"
                + " so the match is unique. Use this instead of rewriting the whole file."
                + " You do not need to read the file first when you already know the text.",
                new string[] { "path", "oldText", "newText" },
                new string[][] {
                    new string[] { "path", "string", "Path of the file to edit" },
                    new string[] { "oldText", "string", "Exact text to replace" },
                    new string[] { "newText", "string", "Replacement text" }
                }));

            // 文書の読み取りは形式ごとにツールを分ける。
            //
            // 1 つの read_document にまとめると、どの形式でも Excel 用の
            // パラメータ(sheet / maxRows)まで載ってしまう。形式ごとに
            // 分ければ、必要なパラメータだけを送れる。
            // どれも既定値を持たせ、説明は短くしてある(定義は毎回の
            // リクエストに載るため、長さがそのままトークンになる)。
            // read_pdf は既定で送る。PDF は shell では読めないため。
            // 設定 pdfTool=false で外せる(定義が毎回のリクエストに載るため)。
            if (cfg == null || cfg.PdfTool)
            {
                tools.Add(Func("read_pdf",
                    "Read a PDF file. Continue with offset=nextOffset when truncated=true.",
                    new string[] { "path" },
                    new string[][] {
                        new string[] { "path", "string", ".pdf path" },
                        new string[] { "offset", "integer", "Start position" },
                    }));
            }

            // read_docx と read_xlsx は既定では送らない(設定 officeTools)。
            // 使う人のほうが少ないうえ、定義が毎回のリクエストに載るため。
            // 実装は残してあり、有効にすれば従来どおり使える。
            if (cfg != null && cfg.OfficeTools)
            {
                tools.Add(Func("read_docx",
                    "Read a .docx file. Continue with offset=nextOffset when truncated=true.",
                    new string[] { "path" },
                    new string[][] {
                        new string[] { "path", "string", ".docx path" },
                        new string[] { "offset", "integer", "Start position" },
                    }));

                tools.Add(Func("read_xlsx",
                    "Read an .xlsx file (cells tab separated)."
                    + " Continue with offset=nextOffset when truncated=true.",
                    new string[] { "path" },
                    new string[][] {
                        new string[] { "path", "string", ".xlsx path" },
                        new string[] { "sheet", "string", "Sheet name" },
                        new string[] { "maxRows", "integer", "Rows per sheet" },
                        new string[] { "offset", "integer", "Start position" },
                    }));
            }

            // list_dir と curl は shell で代用できる(list_dir は ls/dir、
            // curl は curl コマンド)。定義が毎回のリクエストに載るため、
            // 既定では送らない。設定 extraTools で有効にできる。
            bool extra = cfg != null && cfg.ExtraTools;

            // list_dir は単独でも有効にできる(設定 listDirTool)。
            if (ListDirEnabled(cfg))
            {
                tools.Add(Func("list_dir",
                    "List the files and subdirectories in a directory.",
                    new string[] { "path" },
                    new string[][] {
                        new string[] { "path", "string", "Directory to list" },
                        new string[] { "pattern", "string",
                            "Glob pattern to filter files (e.g. *.txt). Defaults to *" }
                    }));
            }

            // curl は単独でも有効にできる(設定 curlTool)。
            if (CurlEnabled(cfg))
            {
                tools.Add(Func("curl",
                    "Send an HTTP/HTTPS request and return the response."
                    + " Uses the configured proxy when one is set.",
                    new string[] { "url" },
                    new string[][] {
                        new string[] { "url", "string", "URL to request" },
                        new string[] { "method", "string",
                            "HTTP method (GET, POST...). Defaults to GET" },
                        new string[] { "headers", "object", "Extra headers" },
                        new string[] { "body", "string", "Request body" }
                    }));
            }

            // ---- メモリ ----
            //
            // システムプロンプトとは別に、セッションをまたいで残したい
            // 覚え書きを読み書きする。容量には上限がある。
            //
            // 既定では送らない(設定 memoryTools で有効にできる)。
            // 実装は残してあり、有効にすれば従来どおり使える。
            if (cfg == null || !cfg.MemoryTools) return tools;

            tools.Add(Func("memory_read",
                "Read your saved memory. The memory is shared across all sessions "
                + "and is already included in your system prompt, but you can call "
                + "this to see the exact current contents and remaining capacity.",
                new string[] { },
                new string[][] { }));

            tools.Add(Func("memory_write",
                "Replace your entire saved memory with new text. Use it to record "
                + "facts worth keeping across sessions (user preferences, project "
                + "conventions, decisions). Keep it short; it has a size limit.",
                new string[] { "text" },
                new string[][] {
                    new string[] { "text", "string", "The new memory contents (replaces everything)" }
                }));

            tools.Add(Func("memory_append",
                "Append a line to your saved memory, keeping what is already there. "
                + "Prefer this over memory_write when adding a new note.",
                new string[] { "text" },
                new string[][] {
                    new string[] { "text", "string", "Text to append (a newline is added)" }
                }));

            tools.Add(Func("memory_clear",
                "Erase your saved memory. Only do this when the user asks for it.",
                new string[] { },
                new string[][] { }));

            return tools;
        }

        // ---------------- 各ツールの実装 ----------------

        // コマンドを実行する。
        //
        // プロキシの設定は、ここで環境変数として渡す。
        // curl / wget / pip などは HTTP_PROXY などを読むので、
        // tau の設定(proxyUrl)と食い違うと取得に失敗する。
        // 会社の環境では、これが無いと shell 経由の取得が通らない。
        static string Shell(string cmd, int timeoutSec, Config cfg)
        {
            if (cmd == null || cmd.Trim().Length == 0) return Err("cmd is empty");
            try
            {
                bool win = Path.DirectorySeparatorChar == '\\';
                // /bin/sh の -c はコマンド全体を一つの引数として受け取る。
                // cmd.exe は独自の引用符規則を持つため従来のコマンドラインを保つ。
                ProcessStartInfo psi = win
                    ? new ProcessStartInfo("cmd.exe", "/c " + cmd)
                    : new ProcessStartInfo("/bin/sh");
                if (!win)
                {
                    psi.ArgumentList.Add("-c");
                    psi.ArgumentList.Add(cmd);
                }
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                ApplyProxyEnvironment(psi, cfg);
                ApplySelfPath(psi);

                using Process p = Process.Start(psi);
                System.Threading.Tasks.Task<byte[]> so = CopyToBytesAsync(p.StandardOutput.BaseStream);
                System.Threading.Tasks.Task<byte[]> se = CopyToBytesAsync(p.StandardError.BaseStream);

                if (!p.WaitForExit(timeoutSec * 1000))
                {
                    try { p.Kill(); } catch { }
                    return Err("timed out after " + timeoutSec + "s: " + cmd);
                }
                p.WaitForExit();

                Dictionary<string, object> d = new();
                d["ok"] = true;
                d["exitCode"] = p.ExitCode;
                d["stdout"] = Clip(DecodeBytes(so.Result));
                d["stderr"] = Clip(DecodeBytes(se.Result));
                return Json.ToString(d);
            }
            catch (Exception ex)
            {
                return Err("shell failed: " + ex.Message);
            }
        }

        // プロキシの設定を環境変数として子プロセスに渡す。
        //
        // 何も設定されていなければ触らない(利用者の環境変数を尊重する)。
        static void ApplyProxyEnvironment(ProcessStartInfo psi, Config cfg)
        {
            if (cfg == null) return;

            // shell 専用の設定があればそちらを優先する。
            // (LLM は直接つなぎ、コマンドだけプロキシ経由にしたい場合)
            string url = !string.IsNullOrEmpty(cfg.ToolProxyUrl)
                ? cfg.ToolProxyUrl : cfg.ProxyUrl;
            bool hasUrl = !string.IsNullOrEmpty(url) && url.Trim().Length > 0;

            if (hasUrl)
            {
                string u = url.Trim();

                // 利用者名とパスワードがあれば URL に埋め込む。
                if (!string.IsNullOrEmpty(cfg.ProxyUser))
                {
                    int schemeEnd = u.IndexOf("://", StringComparison.Ordinal);
                    string scheme = schemeEnd > 0 ? u.Substring(0, schemeEnd + 3) : "";
                    string rest = schemeEnd > 0 ? u.Substring(schemeEnd + 3) : u;

                    if (!rest.Contains("@"))
                    {
                        string user = Uri.EscapeDataString(cfg.ProxyUser);
                        string pass = string.IsNullOrEmpty(cfg.ProxyPass)
                            ? "" : ":" + Uri.EscapeDataString(cfg.ProxyPass);
                        u = scheme + user + pass + "@" + rest;
                    }
                }

                psi.Environment["HTTP_PROXY"] = u;
                psi.Environment["HTTPS_PROXY"] = u;
                psi.Environment["http_proxy"] = u;
                psi.Environment["https_proxy"] = u;

                // ローカル宛はプロキシを通さない(curl の既定に合わせる)。
                if (!psi.Environment.ContainsKey("NO_PROXY"))
                {
                    psi.Environment["NO_PROXY"] = "localhost,127.0.0.1,::1";
                    psi.Environment["no_proxy"] = "localhost,127.0.0.1,::1";
                }
                return;
            }

            // システムのプロキシを使わない設定なら、明示的に無効にする。
            if (!cfg.UseSystemProxy)
            {
                psi.Environment["HTTP_PROXY"] = "";
                psi.Environment["HTTPS_PROXY"] = "";
                psi.Environment["http_proxy"] = "";
                psi.Environment["https_proxy"] = "";
                psi.Environment["NO_PROXY"] = "*";
                psi.Environment["no_proxy"] = "*";
            }
        }

        // 実行中の tau 自身のパスを環境変数で渡す。
        //
        // `tau --pdf2text` のように、同じ exe の別機能を shell から
        // 使いたいことがある。PATH に入っているとは限らないので、
        // 確実なパスを渡しておく。
        static void ApplySelfPath(ProcessStartInfo psi)
        {
            try
            {
                string exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return;

                // `dotnet tau.dll` で動かしている場合、ProcessPath は dotnet。
                // そのまま渡すと tau を起動できないので、dll のパスも付ける。
                //
                // Assembly.Location は単一ファイルにまとめたときに空になる
                // (IL3000)。AppContext.BaseDirectory とアセンブリ名から組み立てる。
                string name = Path.GetFileNameWithoutExtension(exe);
                if (name.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    string dll = Path.Combine(AppContext.BaseDirectory,
                        typeof(ToolExecutor).Assembly.GetName().Name + ".dll");
                    if (File.Exists(dll))
                    {
                        psi.Environment["TAU_EXE"] = exe + " \"" + dll + "\"";
                        return;
                    }
                }

                psi.Environment["TAU_EXE"] = exe;
            }
            catch { }
        }

        static string ReadFile(string path)
        {
            if (path == null || path.Length == 0) return Err("path is not specified");
            try
            {
                if (!File.Exists(path)) return Err("file does not exist: " + path);
                Dictionary<string, object> d = new();
                d["ok"] = true;
                d["content"] = Clip(DecodeBytes(File.ReadAllBytes(path)));
                return Json.ToString(d);
            }
            catch (Exception ex)
            {
                return Err("read_file failed: " + ex.Message);
            }
        }

        static string WriteFile(string path, string content)
        {
            if (path == null || path.Length == 0) return Err("path is not specified");
            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (dir != null && dir.Length > 0 && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                // 既にあるファイルは、その文字コードを引き継ぐ。
                // 新規なら UTF-8 (BOM なし)。
                TextEncoding.Kind kind = TextEncoding.Kind.Utf8;
                if (File.Exists(path))
                {
                    try
                    {
                        byte[] existing = File.ReadAllBytes(path);
                        kind = TextEncoding.Detect(existing, existing.Length);
                    }
                    catch { }
                }
                TextEncoding.WriteFile(path, content == null ? "" : content, kind);

                Dictionary<string, object> d = new();
                d["ok"] = true;
                d["written"] = (content == null ? "" : content).Length;
                d["path"] = Path.GetFullPath(path);
                return Json.ToString(d);
            }
            catch (Exception ex)
            {
                return Err("write_file failed: " + ex.Message);
            }
        }

        // ファイルの一部を置き換える。
        //
        // write_file は全体を送り直すので、大きいファイルほどトークンを
        // 使ううえ、関係ない箇所まで書き換えてしまう危険がある。
        // 変更する部分だけを渡せば、その両方を避けられる。
        //
        // oldText はファイル内で 1 箇所だけに一致しなければならない。
        // 複数一致する場合は、どれを変えるのか決められないので失敗させる
        // (黙って最初の 1 つを変えると、意図しない箇所を壊す)。
        static string EditFile(string path, string oldText, string newText)
        {
            if (path == null || path.Trim().Length == 0) return Err("path is not specified");
            if (oldText == null || oldText.Length == 0) return Err("oldText is not specified");

            string text;
            TextEncoding.Kind kind;
            try
            {
                if (!File.Exists(path)) return Err("file not found: " + path);
                // 文字コードを判定して読む。Shift-JIS のファイルでも
                // 文字化けせず、oldText と一致する。
                byte[] data = File.ReadAllBytes(path);
                text = TextEncoding.Decode(data, out kind);
            }
            catch (Exception ex)
            {
                return Err("edit failed: " + ex.Message);
            }

            // 改行の違いで一致しないことがあるので、両方の書き方で探す。
            string normalized = text.Replace("\r\n", "\n");
            string needle = oldText.Replace("\r\n", "\n");

            int first = normalized.IndexOf(needle, StringComparison.Ordinal);
            if (first < 0)
            {
                Dictionary<string, object> e = new();
                e["error"] = "oldText was not found in " + path;
                e["hint"] = "read the file and copy the text exactly";
                return Json.ToString(e);
            }

            int second = normalized.IndexOf(needle, first + needle.Length, StringComparison.Ordinal);
            if (second >= 0)
            {
                Dictionary<string, object> e = new();
                e["error"] = "oldText matches more than one place in " + path;
                e["hint"] = "include more surrounding text so the match is unique";
                e["occurrences"] = 2;
                return Json.ToString(e);
            }

            string replaced = normalized.Substring(0, first)
                + (newText ?? "")
                + normalized.Substring(first + needle.Length);

            try
            {
                // 元のファイルが CRLF だったなら、それに合わせて書き戻す。
                bool crlf = text.Contains("\r\n");
                string output = crlf ? replaced.Replace("\n", "\r\n") : replaced;

                // 元の文字コードのまま書き戻す(UTF-8 に変えない)。
                TextEncoding.WriteFile(path, output, kind);

                Dictionary<string, object> d = new();
                d["ok"] = true;
                d["path"] = Path.GetFullPath(path);
                d["replaced"] = needle.Length;
                d["written"] = (newText ?? "").Length;
                return Json.ToString(d);
            }
            catch (Exception ex)
            {
                return Err("edit failed: " + ex.Message);
            }
        }

        // 形式を指定して読む。拡張子が合わない場合は、使うべきツールを案内する。
        static string ReadTyped(string kind, string expectedExt, string path,
                                string sheet, int maxRows, int offset)
        {
            if (path == null || path.Trim().Length == 0) return Err("path is not specified");
            path = path.Trim();

            if (!File.Exists(path)) return Err("file does not exist: " + path);

            string ext = Path.GetExtension(path).ToLowerInvariant();
            string tool = "read_" + (kind == "word" ? "docx" : kind == "excel" ? "xlsx" : "pdf");

            if (ext != expectedExt && !MatchesAlias(kind, ext))
            {
                string other = ToolForExtension(ext);
                if (other != null)
                {
                    return Err(tool + " reads " + expectedExt + " files, but this is "
                        + ext + ". Use " + other + " instead.");
                }
                return Err("unsupported file type: " + ext + " (" + tool
                    + " reads " + expectedExt + " files)");
            }

            return ReadDocument(path, sheet, maxRows, offset, 0);
        }

        // .docm を .docx として、.xlsm を .xlsx として扱う。
        static bool MatchesAlias(string kind, string ext)
        {
            if (kind == "word" && ext == ".docm") return true;
            if (kind == "excel" && ext == ".xlsm") return true;
            return false;
        }

        // 拡張子に対応するツール名。無ければ null。
        static string ToolForExtension(string ext)
        {
            switch (ext)
            {
                case ".pdf": return "read_pdf";
                case ".docx":
                case ".docm": return "read_docx";
                case ".xlsx":
                case ".xlsm": return "read_xlsx";
                default: return null;
            }
        }

        // PDF / Word / Excel を、COM を使わずに読む。
        //
        // 解析は DocumentText が行う(PDF / Word / Excel のパーサを直接呼ぶ)。
        // 以前は pdf2text.exe などを子プロセスで起動していたが、
        // exe ごとに .NET ランタイムを抱えて合計 150MB になっていた。
        static string ReadDocument(string path, string sheet, int maxRows,
                                   int offset, int limit)
        {
            if (path == null || path.Trim().Length == 0) return Err("path is not specified");
            path = path.Trim();

            if (!File.Exists(path)) return Err("file does not exist: " + path);

            string kind = DocumentKind(path);
            if (kind.Length == 0)
            {
                return Err("unsupported file type: " + Path.GetExtension(path)
                    + " (read_document handles .pdf, .docx and .xlsx)");
            }
            if (kind == "legacy")
            {
                return Err("the old binary format (" + Path.GetExtension(path)
                    + ") is not supported. Open it once in Office and save it as "
                    + "PDF, .docx or .xlsx.");
            }

            string sheetName = sheet != null ? sheet.Trim() : null;
            int rows = maxRows > 0 ? maxRows : 200;

            DocumentJson.Result r = DocumentText.Read(kind, path, sheetName, rows);

            Dictionary<string, object> d = new();
            d["ok"] = true;
            d["path"] = Path.GetFullPath(path);
            d["type"] = kind;
            if (kind == "pdf") d["pages"] = r.Pages;
            if (kind == "excel") d["maxRows"] = rows;

            if (r.Text == null)
            {
                string message = r.Error;
                if (string.IsNullOrEmpty(message)) message = "could not read the document";
                if (!string.IsNullOrEmpty(r.Describe))
                    message += " (" + kind + ": " + r.Describe + ")";
                return Err(message);
            }

            string text = r.Text;
            int total = text.Length;
            d["length"] = total;

            // 大きな文書は分割して返す。1 回で全部を返すと、
            // コンテキストを溢れさせるため。offset を変えて続きを読む。
            int start = offset > 0 ? offset : 0;
            if (start > total) start = total;

            int len = limit > 0 ? limit : CHUNK_SIZE;
            if (len > MAX_OUTPUT) len = MAX_OUTPUT;
            if (start + len > total) len = total - start;

            d["offset"] = start;
            d["returned"] = len;
            d["content"] = text.Substring(start, len);

            bool more = start + len < total;
            d["truncated"] = more;
            if (more)
            {
                d["nextOffset"] = start + len;
                d["hint"] = "The document is longer than one result. Call "
                    + "read_document again with offset=" + (start + len)
                    + " to read the rest.";
            }
            return Json.ToString(d);
        }

        // 拡張子から形式を判定する。
        static string DocumentKind(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            switch (ext)
            {
                case ".pdf": return "pdf";
                case ".docx":
                case ".docm": return "word";
                case ".xlsx":
                case ".xlsm": return "excel";
                case ".pptx":
                case ".pptm": return "powerpoint";
                case ".doc":
                case ".xls":
                case ".ppt": return "legacy";
                default: return "";
            }
        }

        static string ListDir(string path, string pattern)
        {
            if (path == null || path.Length == 0) path = ".";
            if (pattern == null || pattern.Length == 0) pattern = "*";
            try
            {
                StringBuilder list = new StringBuilder();
                List<object> entries = new();

                string[] dirs = Directory.GetDirectories(path);
                foreach (string den in dirs)
                {
                    string name = Path.GetFileName(den);
                    list.Append("[DIR ]  ").Append(name).Append("/\n");
                    Dictionary<string, object> e = new();
                    e["type"] = "dir"; e["name"] = name; e["path"] = den;
                    entries.Add(e);
                }

                string[] files = Directory.GetFiles(path, pattern);
                foreach (string f in files)
                {
                    string name = Path.GetFileName(f);
                    long size = new FileInfo(f).Length;
                    list.Append("[FILE]  ").Append(name).Append("  ").Append(HumanSize(size)).Append("\n");
                    Dictionary<string, object> e = new();
                    e["type"] = "file"; e["name"] = name; e["size"] = size; e["path"] = f;
                    entries.Add(e);
                }

                Dictionary<string, object> d = new();
                d["ok"] = true;
                d["path"] = Path.GetFullPath(path);
                d["total"] = dirs.Length + files.Length;
                d["list"] = list.ToString();
                d["entries"] = entries;
                return Json.ToString(d);
            }
            catch (Exception ex)
            {
                return Err("list_dir failed: " + ex.Message);
            }
        }

        static string HumanSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.##") + " MB";
            return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##") + " GB";
        }

        static string Curl(Config cfg, string url, string method, object headersObj, string body)
        {
            if (url == null || url.Trim().Length == 0) return Err("url is not specified");
            if (method == null || method.Trim().Length == 0)
                method = (body != null && body.Length > 0) ? "POST" : "GET";
            method = method.Trim().ToUpperInvariant();

            try
            {
                LlmClient.ApplyTls();   // HTTPS 先でも TLS 1.2 以上を使えるようにする

                SocketsHttpHandler handler = new SocketsHttpHandler();
                handler.AllowAutoRedirect = false;
                ProxyHelper.ApplyHttp(handler, cfg);

                using (HttpClient client = new HttpClient(handler))
                {
                    client.Timeout = TimeSpan.FromSeconds(cfg.ToolTimeoutSec);

                    using (HttpRequestMessage req =
                           new HttpRequestMessage(new HttpMethod(method), url.Trim()))
                    {
                        Dictionary<string, object> headers = headersObj as Dictionary<string, object>;
                        if (headers != null)
                        {
                            foreach (KeyValuePair<string, object> kv in headers)
                            {
                                string v = Json.AsString(kv.Value);
                                // Content-Type はコンテンツ側のヘッダ
                                if (String.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                req.Headers.TryAddWithoutValidation(kv.Key, v);
                            }
                        }

                        if (body != null && body.Length > 0)
                        {
                            byte[] data = Encoding.UTF8.GetBytes(body);
                            req.Content = new ByteArrayContent(data);

                            string ctype = "application/json";
                            if (headers != null)
                            {
                                foreach (KeyValuePair<string, object> kv in headers)
                                    if (String.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                                        ctype = Json.AsString(kv.Value);
                            }
                            req.Content.Headers.ContentType =
                                System.Net.Http.Headers.MediaTypeHeaderValue.Parse(ctype);
                        }

                        using (HttpResponseMessage resp = client.Send(req,
                            HttpCompletionOption.ResponseContentRead))
                        {
                            byte[] raw = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                            string respBody = DecodeBytes(raw);

                            Dictionary<string, object> d = new();
                            d["ok"] = true;
                            d["status"] = (int)resp.StatusCode;
                            d["url"] = url.Trim();
                            d["body"] = Clip(respBody, MAX_CURL_OUTPUT);
                            return Json.ToString(d);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                return Err("curl failed: " + ex.Message);
            }
        }

        // ---------------- 文字コード判定 ----------------

        // エラー応答の本文読み取り用に外部から使えるようにしたもの
        public static string DecodeBytesPublic(byte[] data) { return DecodeBytes(data); }
        public static byte[] ReadAllBytesPublic(Stream s) { return ReadAllBytes(s); }

        // バイト列を文字列にする。
        //
        // 判定と復号は TextEncoding に任せる。BOM の有無、UTF-8 として
        // 妥当か、そうでなければ Shift-JIS か、を中身から決める。
        // 以前は Console.OutputEncoding を見ていたが、リダイレクトされた
        // 環境では当てにならず、InvariantGlobalization では
        // Encoding.GetEncoding(932) も使えないため、自前の対応表を使う。
        static string DecodeBytes(byte[] data)
        {
            if (data == null || data.Length == 0) return "";
            try { return TextEncoding.Decode(data); }
            catch { }
            return Encoding.ASCII.GetString(data);
        }

        static System.Threading.Tasks.Task<byte[]> CopyToBytesAsync(Stream s)
        {
            return System.Threading.Tasks.Task.Run(() =>
            {
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            });
        }

        static byte[] ReadAllBytes(Stream s)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        static string Clip(string s)
        {
            return Clip(s, MAX_OUTPUT);
        }

        static string Clip(string s, int limit)
        {
            if (s == null) return "";
            if (s.Length <= limit) return s;

            // 上限を超えたら切り詰める。結果全体が上限を超えないよう、
            // 案内文の分を差し引いて切る。
            string note = "\n...[output truncated: the result was longer than "
                + limit + " characters]";
            int keep = limit - note.Length;
            if (keep < 0) keep = 0;
            return s.Substring(0, keep) + note;
        }

        // ---------------- メモリ ----------------

        static string MemoryRead(Config cfg)
        {
            string text = Memory.Load();
            Dictionary<string, object> d = new();
            d["ok"] = true;
            d["memory"] = text;
            d["usage"] = Memory.Usage(text, cfg);
            return Json.ToString(d);
        }

        static string MemoryWrite(string text, Config cfg)
        {
            string error;
            if (!Memory.Save(text, cfg, out error)) return Err(error);

            Dictionary<string, object> d = new();
            d["ok"] = true;
            d["usage"] = Memory.Usage(text, cfg);
            return Json.ToString(d);
        }

        static string MemoryAppend(string text, Config cfg)
        {
            if (string.IsNullOrWhiteSpace(text)) return Err("text is empty");

            string current = Memory.Load();
            StringBuilder sb = new(current);
            if (sb.Length > 0 && sb[sb.Length - 1] != '\n') sb.Append('\n');
            sb.Append(text.Trim());

            string error;
            if (!Memory.Save(sb.ToString(), cfg, out error)) return Err(error);

            Dictionary<string, object> d = new();
            d["ok"] = true;
            d["usage"] = Memory.Usage(sb.ToString(), cfg);
            return Json.ToString(d);
        }

        static string MemoryClear(Config cfg)
        {
            string error;
            if (!Memory.Clear(cfg, out error)) return Err(error);

            Dictionary<string, object> d = new();
            d["ok"] = true;
            d["usage"] = Memory.Usage("", cfg);
            return Json.ToString(d);
        }

        static string Err(string message)
        {
            Dictionary<string, object> d = new();
            d["error"] = message;
            return Json.ToString(d);
        }
    }
}
