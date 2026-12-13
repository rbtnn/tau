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
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Tau
{
    // =======================================================================
    //  設定
    //
    //  tau-web とは独立した設定ファイルを持つ。
    //  優先度: 環境変数 < tau.json
    //  保存先: %APPDATA%\tau-cli\tau.json
    //          (Linux では ~/.config/tau-cli/tau.json)
    // =======================================================================
    class Config
    {
        public string ApiBaseUrl;          // OpenAI 互換 /chat/completions の URL
        public string SecretKey;           // API キー
        public string Model;               // 使用するモデル名

        // Ambiguous 幅の文字(罫線・丸数字・矢印など)を何桁として扱うか。
        //   0 … 自動(実測して決める)
        //   1 … 1 桁(半角)
        //   2 … 2 桁(全角)
        // 古い Windows Terminal では 1 桁で描かれることがあり、
        // 表や罫線が崩れる。その場合は 1 を指定する。
        public int AmbiguousWidth;

        // 音声の文字起こし(audio2text)。
        // audioApiUrl が空なら llmApiUrl から /audio/transcriptions を組み立てる。
        public string AudioApiUrl;
        public string AudioModel;          // whisper-1 など

        public bool AllowTools;            // ツール実行を許可するか

        // メモリをツールとして使えるようにするか。
        // 既定は false。メモリの内容はシステムプロンプトに含まれるので、
        // 読み書きのツールを送らなくても参照はできる。4 つのツール定義は
        // 毎回のリクエストに載るため、既定では送らない。
        // 実装(Memory と ToolExecutor の分岐)は残してある。
        public bool MemoryTools;

        // list_dir と curl をツールとして使えるようにするか。
        // どちらも shell で代用できる(list_dir は ls/dir、curl は curl コマンド)。
        // 定義が毎回のリクエストに載るため、既定では送らない。
        public bool ExtraTools;

        // curl だけを有効にする。extraTools は list_dir と curl の両方を
        // 有効にするので、HTTP 取得だけを使いたいときに使う。
        public bool CurlTool;

        // list_dir だけを有効にする。
        public bool ListDirTool;

        // read_pdf をツールとして送るか。
        //
        // 既定は false。PDF は `tau --pdf2text` でテキストにできるので、
        // ツールを送らずにその方法をシステムプロンプトで教えるほうが
        // 効率的(定義が毎回のリクエストに載らない)。
        // true にすると、モデルは read_pdf を直接呼ぶ。
        public bool PdfTool;

        // read_docx と read_xlsx をツールとして使えるようにするか。
        // 既定は false。PDF の read_pdf だけを既定で送る。
        // 実装は残してあり、有効にすれば従来どおり使える。
        public bool OfficeTools;
        public bool EmitReasoning;         // 思考(reasoning)を表示するか
        public int MaxToolsPerTurn;        // 1 ターンで実行するツールの上限
        public int ToolTimeoutSec;         // ツールのタイムアウト(秒)
        public int ContextWindow;          // コンテキスト上限(推定トークン)
        public int ReserveTokens;          // 応答用に確保するトークン
        public int KeepRecentTokens;       // 要約せず残す直近トークン数

        // メモリ機能の上限(文字数)。エージェントが自分で読み書きする
        // 覚え書きの容量。0 以下なら既定値(8000)を使う。
        public int MemoryMaxChars;

        public string ProxyUrl;
        public string ProxyUser;
        public string ProxyPass;
        public bool UseSystemProxy;

        // shell に渡すプロキシ。空なら ProxyUrl と同じものを使う。
        // ベンチマークのように「LLM は直接、shell だけプロキシ経由」と
        // したいときに使う。
        public string ToolProxyUrl;

        public string SystemPrompt;
        // コンソール入力のエンコーディング。
        //   "utf-8"     … UTF-8 (CP65001)
        //   "shift-jis" … Shift-JIS (CP932)。Windows の既定で、日本語入力が安定する
        //   "default"   … コンソール/OS の既定に任せる(変更しない)
        public string InputEncoding;
        public string ConfigPath;          // 設定ファイルのパス(保存先)

        // 設定を複製する。ベンチマークのように、一部だけ変えて
        // 使い回したいときに使う(元の設定は変えない)。
        public Config Clone()
        {
            return (Config)MemberwiseClone();
        }

        public Config(string configPathArg)
        {
            ApiBaseUrl = Env("LLM_API_URL", "https://api.openai.com/v1/chat/completions");
            SecretKey = Env("LLM_API_KEY", "");
            ProxyUrl = Env("LLM_PROXY_URL", "");
            ProxyUser = Env("LLM_PROXY_USERNAME", "");
            ProxyPass = Env("LLM_PROXY_PASSWORD", "");
            UseSystemProxy = Env("LLM_USE_SYSTEM_PROXY", "1") == "1";
            ToolProxyUrl = Env("TAU_TOOL_PROXY_URL", "");

            Model = Env("LLM_MODEL", "gpt-4o-mini");

            AmbiguousWidth = SafeInt(Env("TAU_AMBIGUOUS_WIDTH", "0"), 0);
            if (AmbiguousWidth < 0 || AmbiguousWidth > 2) AmbiguousWidth = 0;

            AudioApiUrl = Env("TAU_AUDIO_API_URL", "");
            AudioModel = Env("TAU_AUDIO_MODEL", "whisper-1");
            EmitReasoning = Env("LLM_EMIT_REASONING", "1") == "1";
            AllowTools = Env("ALLOW_TOOLS", "1") == "1";
            MemoryTools = Env("TAU_MEMORY_TOOLS", "0") == "1";
            ExtraTools = Env("TAU_EXTRA_TOOLS", "0") == "1";
            CurlTool = Env("TAU_CURL_TOOL", "0") == "1";
            ListDirTool = Env("TAU_LIST_DIR_TOOL", "0") == "1";
            PdfTool = Env("TAU_PDF_TOOL", "0") == "1";
            OfficeTools = Env("TAU_OFFICE_TOOLS", "0") == "1";
            MaxToolsPerTurn = SafeInt(Env("MAX_TOOLS_PER_TURN", "16"), 16);
            ToolTimeoutSec = SafeInt(Env("TOOL_TIMEOUT_SEC", "30"), 30);
            // コンテキストの既定値。
            //
            // 以前は 64000 / 12000 / 20000 で、閾値が 52000 だった。
            // 最近のモデルは 100 万トークン級が多く、早すぎる整理は
            // 要約リクエストでトークンを無駄に使う。既定を広げる。
            //   閾値 = 200000 - 30000 = 170000。その 90% で整理を始める。
            // 小さいモデルを使う場合は contextWindow を下げる。
            ContextWindow = SafeInt(Env("LLM_CONTEXT_WINDOW", "200000"), 200000);
            ReserveTokens = SafeInt(Env("LLM_RESERVE_TOKENS", "30000"), 30000);
            KeepRecentTokens = SafeInt(Env("LLM_KEEP_RECENT_TOKENS", "40000"), 40000);
            MemoryMaxChars = SafeInt(Env("TAU_MEMORY_MAX_CHARS", "8000"), 8000);


            // auto は「コンソールに合わせる」。
            // chcp 65001 のコンソールなら UTF-8、それ以外は Shift-JIS(CP932)。
            InputEncoding = Env("TAU_INPUT_ENCODING", "auto");

            // システムプロンプトは短く保つ。ここは毎回送られる固定費なので、
            // 長くするとツールの往復回数ぶんだけ効いてくる。
            // ツールの使い方は各ツールの説明に書いてあるので、ここでは
            // 「必要なときだけ使う」「1 回でまとめる」だけを伝える。
            // ツールの往復は、そのままトークンと時間になる。使う回数を
            // 減らすよう、ここで一度だけ強く伝える(各ツールの説明は短い)。
            SystemPrompt = Env("AI_SYSTEM_PROMPT",
                "You are a console AI agent running on the user's machine."
                + " Use the tools when a task needs files or commands."
                + " Finish with as few tool calls as you can: combine steps into one"
                + " command, and do not re-read or re-run something you already know"
                + " the result of. When an edit tool reports success, that is enough;"
                + " do not print the file again to confirm it."
                + " Ask before anything dangerous or irreversible."
                + " If a file is not where the request says, look around before"
                + " giving up; names are often slightly different."
                + " To read a PDF, run \"$TAU_EXE\" --pdf2text <file.pdf>"
                + " (TAU_EXE holds the path of this program)."
                + " Reply concisely in plain text (the output is a terminal).");

            ConfigPath = (configPathArg != null && configPathArg.Trim().Length > 0)
                ? configPathArg.Trim()
                : Env("TAU_CONFIG", "");

            ApplyConfigFile();
        }

        // ---------------- 設定ファイル ----------------

        // tau 独自の設定ファイル
        public static string DefaultConfigPath()
        {
            return Path.Combine(TauDataDir(), "tau.json");
        }

        // tau-cli 独自のデータディレクトリ(設定とセッションの保存先)。
        // tau-web とは共有しない。
        //
        // TAU_DATA_DIR が設定されていればそれを使う。
        // Windows では %APPDATA% を環境変数で差し替えられないため、
        // テストや複数プロファイルで保存先を分けるにはこれを使う。
        public static string TauDataDir()
        {
            string dir = Environment.GetEnvironmentVariable("TAU_DATA_DIR");
            if (dir != null && dir.Trim().Length > 0) return dir.Trim();
            return AppDirUnder("tau-cli");
        }

        // 旧バージョンが使っていたデータディレクトリ。
        // ここにデータがあれば、新しい場所へ 1 度だけコピーする。
        //
        // TAU_DATA_DIR が設定されている場合は、その親に "tau" を作る。
        // そうしないと、保存先を一時ディレクトリに切り替えたテストが
        // 実ユーザーの %APPDATA%\tau を読み書きしてしまう。
        public static string LegacyDataDir()
        {
            string dir = Environment.GetEnvironmentVariable("TAU_DATA_DIR");
            if (dir != null && dir.Trim().Length > 0)
            {
                string parent = Path.GetDirectoryName(Path.GetFullPath(dir.Trim()));
                if (!string.IsNullOrEmpty(parent)) return Path.Combine(parent, "tau");
            }
            return AppDirUnder("tau");
        }

        // 新しい場所が無く、旧い場所にある場合に中身をコピーする。
        // 旧い場所は消さない(利用者が自分で判断できるように)。
        // コピーした場合は true。
        public static bool MigrateLegacyData()
        {
            string oldDir = LegacyDataDir();
            string newDir = TauDataDir();

            try
            {
                if (!Directory.Exists(oldDir)) return false;
                // 新しい場所に既にデータがあるなら移行しない
                // (利用者が新しく使い始めている可能性がある)
                if (Directory.Exists(newDir) && Directory.GetFileSystemEntries(newDir).Length > 0)
                    return false;

                CopyDirectory(oldDir, newDir);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ディレクトリを再帰的にコピーする(既存ファイルは上書きしない)。
        static void CopyDirectory(string from, string to)
        {
            Directory.CreateDirectory(to);

            string[] files;
            try { files = Directory.GetFiles(from); }
            catch { files = new string[0]; }

            for (int i = 0; i < files.Length; i++)
            {
                string name = Path.GetFileName(files[i]);
                string dest = Path.Combine(to, name);
                if (File.Exists(dest)) continue;   // 上書きしない
                try { File.Copy(files[i], dest, false); }
                catch { }
            }

            string[] dirs;
            try { dirs = Directory.GetDirectories(from); }
            catch { dirs = new string[0]; }

            for (int i = 0; i < dirs.Length; i++)
            {
                string name = Path.GetFileName(dirs[i]);
                CopyDirectory(dirs[i], Path.Combine(to, name));
            }
        }

        static string AppDirUnder(string name)
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(appData))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(home)) home = ".";
                return Path.Combine(home, ".config", name);
            }
            return Path.Combine(appData, name);
        }

        void ApplyConfigFile()
        {
            string path = ConfigPath;
            if (path == null || path.Trim().Length == 0)
                path = DefaultConfigPath();

            ConfigPath = path;
            if (!File.Exists(path))
            {
                // 設定ファイルが無くても環境変数だけで動く。保存時に作成する。
                return;
            }

            try
            {
                object o = Json.Parse(File.ReadAllText(path, Encoding.UTF8));
                ApplyDict(o as Dictionary<string, object>);
            }
            catch (Exception ex)
            {
                Console.WriteLine("[config] failed to load the config file: " + ex.Message);
            }
        }

        void ApplyDict(Dictionary<string, object> m)
        {
            if (m == null) return;

            if (Has(m, "llmApiUrl")) ApiBaseUrl = Json.AsString(Get(m, "llmApiUrl"));
            if (Has(m, "llmApiKey")) SecretKey = Json.AsString(Get(m, "llmApiKey"));
            if (Has(m, "ambiguousWidth")) AmbiguousWidth = Json.AsInt(Get(m, "ambiguousWidth"));
            if (AmbiguousWidth < 0 || AmbiguousWidth > 2) AmbiguousWidth = 0;
            if (Has(m, "audioApiUrl")) AudioApiUrl = Json.AsString(Get(m, "audioApiUrl"));
            if (Has(m, "audioModel")) AudioModel = Json.AsString(Get(m, "audioModel"));
            if (Has(m, "model")) Model = Json.AsString(Get(m, "model"));
            if (Has(m, "allowTools")) AllowTools = AsBool(Get(m, "allowTools"));
            if (Has(m, "memoryTools")) MemoryTools = AsBool(Get(m, "memoryTools"));
            if (Has(m, "extraTools")) ExtraTools = AsBool(Get(m, "extraTools"));
            if (Has(m, "curlTool")) CurlTool = AsBool(Get(m, "curlTool"));
            if (Has(m, "listDirTool")) ListDirTool = AsBool(Get(m, "listDirTool"));
            if (Has(m, "pdfTool")) PdfTool = AsBool(Get(m, "pdfTool"));
            if (Has(m, "officeTools")) OfficeTools = AsBool(Get(m, "officeTools"));
            if (Has(m, "emitReasoning")) EmitReasoning = AsBool(Get(m, "emitReasoning"));
            if (Has(m, "maxToolsPerTurn")) MaxToolsPerTurn = Json.AsInt(Get(m, "maxToolsPerTurn"));
            if (Has(m, "toolTimeoutSec")) ToolTimeoutSec = Json.AsInt(Get(m, "toolTimeoutSec"));
            if (Has(m, "contextWindow")) ContextWindow = Json.AsInt(Get(m, "contextWindow"));
            if (Has(m, "reserveTokens")) ReserveTokens = Json.AsInt(Get(m, "reserveTokens"));
            if (Has(m, "keepRecentTokens")) KeepRecentTokens = Json.AsInt(Get(m, "keepRecentTokens"));
            if (Has(m, "memoryMaxChars")) MemoryMaxChars = Json.AsInt(Get(m, "memoryMaxChars"));
            if (Has(m, "preserveRecentTokens")) KeepRecentTokens = Json.AsInt(Get(m, "preserveRecentTokens"));
            if (Has(m, "proxyUrl")) ProxyUrl = Json.AsString(Get(m, "proxyUrl"));
            if (Has(m, "proxyUser")) ProxyUser = Json.AsString(Get(m, "proxyUser"));
            if (Has(m, "proxyPass")) ProxyPass = Json.AsString(Get(m, "proxyPass"));
            if (Has(m, "useSystemProxy")) UseSystemProxy = AsBool(Get(m, "useSystemProxy"));
            if (Has(m, "systemPrompt")) SystemPrompt = Json.AsString(Get(m, "systemPrompt"));
            if (Has(m, "inputEncoding")) InputEncoding = Json.AsString(Get(m, "inputEncoding"));
        }

        public Dictionary<string, object> ToDict()
        {
            Dictionary<string, object> m = new();
            m["llmApiUrl"] = ApiBaseUrl;
            m["llmApiKey"] = SecretKey;
            m["ambiguousWidth"] = AmbiguousWidth;
            m["audioApiUrl"] = AudioApiUrl;
            m["audioModel"] = AudioModel;
            m["model"] = Model;
            m["allowTools"] = AllowTools;
            m["memoryTools"] = MemoryTools;
            m["extraTools"] = ExtraTools;
            m["curlTool"] = CurlTool;
            m["listDirTool"] = ListDirTool;
            m["pdfTool"] = PdfTool;
            m["officeTools"] = OfficeTools;
            m["emitReasoning"] = EmitReasoning;
            m["maxToolsPerTurn"] = MaxToolsPerTurn;
            m["toolTimeoutSec"] = ToolTimeoutSec;
            m["contextWindow"] = ContextWindow;
            m["reserveTokens"] = ReserveTokens;
            m["keepRecentTokens"] = KeepRecentTokens;
            m["memoryMaxChars"] = MemoryMaxChars;
            m["proxyUrl"] = ProxyUrl;
            m["proxyUser"] = ProxyUser;
            m["proxyPass"] = ProxyPass;
            m["useSystemProxy"] = UseSystemProxy;
            m["systemPrompt"] = SystemPrompt;
            m["inputEncoding"] = InputEncoding;
            return m;
        }

        // 設定をファイルへ保存する(/model での切り替えを次回も維持するため)
        //
        // 手で追記した項目などを失わないよう、既存ファイルの内容を読み込んでから
        // 上書きする(tau が扱わないキーはそのまま引き継ぐ)。
        public void Save()
        {
            try
            {
                Dictionary<string, object> m = ToDict();

                // 既存ファイルのうち tau が扱わないキーを引き継ぐ
                // (手で追記した設定を失わないため)
                try
                {
                    if (File.Exists(ConfigPath))
                    {
                        object o = Json.Parse(File.ReadAllText(ConfigPath, Encoding.UTF8));
                        Dictionary<string, object> old = o as Dictionary<string, object>;
                        if (old != null)
                        {
                            foreach (KeyValuePair<string, object> kv in old)
                                if (!m.ContainsKey(kv.Key)) m[kv.Key] = kv.Value;
                        }
                    }
                }
                catch { }

                // 廃止したキーは保存時に取り除く(models は tau では使わない)
                m.Remove("models");

                string dir = Path.GetDirectoryName(ConfigPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(ConfigPath, Json.ToString(m), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Console.WriteLine("[config] failed to save: " + ex.Message);
            }
        }

        // ---------------- 小物 ----------------

        static bool AsBool(object o)
        {
            if (o is bool) return (bool)o;
            string s = Json.AsString(o).Trim().ToLowerInvariant();
            return s == "true" || s == "1" || s == "on" || s == "yes";
        }

        static bool Has(Dictionary<string, object> m, string k)
        {
            return m != null && m.ContainsKey(k);
        }

        static object Get(Dictionary<string, object> m, string k)
        {
            return Has(m, k) ? m[k] : null;
        }

        static string Env(string name, string def)
        {
            string v = Environment.GetEnvironmentVariable(name);
            if (v == null || v.Trim().Length == 0) return def;
            return v.Trim();
        }

        static int SafeInt(string s, int def)
        {
            int n;
            if (int.TryParse(s, out n)) return n;
            return def;
        }
    }
}
