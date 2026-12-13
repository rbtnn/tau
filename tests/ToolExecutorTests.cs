using System.Text;
using Tau;

namespace Tau.Tests
{
    [Collection("env")]
    public class ToolExecutorTests : IDisposable
    {
        readonly TauRunner runner = new();

        public void Dispose() => runner.Dispose();

        static Dictionary<string, object> Shell(string command)
        {
            var cfg = new Config("") { ToolTimeoutSec = 5 };
            string result = ToolExecutor.Execute("shell",
                Json.ToString(new Dictionary<string, object> { ["cmd"] = command }), cfg);
            var parsed = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.False(parsed.ContainsKey("error"), result);
            return parsed;
        }

        [Theory]
        [InlineData("echo HELLO WITH SPACES", "HELLO WITH SPACES")]
        [InlineData("echo FIRST && echo SECOND", "FIRST\nSECOND")]
        public void ShellReceivesTheEntireCommand(string command, string expected)
        {
            var result = Shell(command);
            Assert.Equal(0, Json.AsInt(result["exitCode"]));
            string actual = Json.AsString(result["stdout"]).Replace("\r\n", "\n");
            Assert.Equal(expected, string.Join("\n", actual.Trim().Split('\n').Select(s => s.TrimEnd())));
        }

        [Fact]
        public void ShellPreservesQuotedFilePaths()
        {
            string path = Path.Combine(runner.WorkDir, "file with spaces.txt");
            File.WriteAllText(path, "QUOTED_PATH_OK");
            string command = (OperatingSystem.IsWindows() ? "type" : "cat") + " \"" + path + "\"";
            var result = Shell(command);
            Assert.Equal(0, Json.AsInt(result["exitCode"]));
            Assert.Equal("QUOTED_PATH_OK", Json.AsString(result["stdout"]));
        }

        [Fact]
        public void ShellReturnsStderrAndNonZeroExitCode()
        {
            var result = Shell("echo ERROR_MARKER >&2 & exit 7".Replace(" & ",
                OperatingSystem.IsWindows() ? " & " : "; "));
            Assert.Equal(7, Json.AsInt(result["exitCode"]));
            Assert.Equal("ERROR_MARKER", Json.AsString(result["stderr"]).Trim());
            Assert.Equal("", Json.AsString(result["stdout"]));
        }

        // ---- edit ----

        static string Edit(string path, string oldText, string newText)
        {
            var cfg = new Config("") { ToolTimeoutSec = 5 };
            Dictionary<string, object> a = new();
            a["path"] = path;
            a["oldText"] = oldText;
            a["newText"] = newText;
            return ToolExecutor.Execute("edit", Json.ToString(a), cfg);
        }

        [Fact]
        public void EditReplacesOneOccurrence()
        {
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "config.ini");
            File.WriteAllText(path, "host=localhost\nport=8080\ndebug=true\n");

            string result = Edit(path, "port=8080", "port=9090");
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.False(d.ContainsKey("error"), result);

            string text = File.ReadAllText(path).Replace("\r\n", "\n");
            Assert.Equal("host=localhost\nport=9090\ndebug=true\n", text);
        }

        [Fact]
        public void EditFailsWhenTheTextIsNotFound()
        {
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "a.txt");
            File.WriteAllText(path, "hello\n");

            string result = Edit(path, "goodbye", "hi");
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.True(d.ContainsKey("error"), result);
            Assert.Contains("not found", Json.AsString(d["error"]));

            // ファイルは変わっていない
            Assert.Equal("hello\n", File.ReadAllText(path).Replace("\r\n", "\n"));
        }

        [Fact]
        public void EditFailsWhenTheTextMatchesMoreThanOnce()
        {
            // 同じ文字列が複数あるときは、どれを変えるか決められないので失敗する。
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "a.txt");
            File.WriteAllText(path, "x = 1\nx = 1\n");

            string result = Edit(path, "x = 1", "x = 2");
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.True(d.ContainsKey("error"), result);
            Assert.Contains("more than one place", Json.AsString(d["error"]));

            // ファイルは変わっていない(最初の 1 つだけ書き換えたりしない)
            Assert.Equal("x = 1\nx = 1\n", File.ReadAllText(path).Replace("\r\n", "\n"));
        }

        [Fact]
        public void EditKeepsCrlfLineEndings()
        {
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "a.txt");
            File.WriteAllText(path, "one\r\ntwo\r\n");

            string result = Edit(path, "two", "TWO");
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.False(d.ContainsKey("error"), result);

            Assert.Equal("one\r\nTWO\r\n", File.ReadAllText(path));
        }

        [Fact]
        public void EditFailsForAMissingFile()
        {
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "missing.txt");

            string result = Edit(path, "a", "b");
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.True(d.ContainsKey("error"), result);
        }

        [Fact]
        public void ReadFileReadsShiftJisJapanese()
        {
            // Shift-JIS のファイルを読んでも文字化けしない。
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "sjis.txt");
            byte[] data = new byte[]
            {
                0x96, 0xbc, 0x91, 0x4f, 0x3d, 0x91, 0xbe, 0x98, 0x59, 0x0a,  // 名前=太郎
                0x93, 0x73, 0x8e, 0x73, 0x3d, 0x93, 0x8c, 0x8b, 0x9e, 0x0a,  // 都市=東京
            };
            File.WriteAllBytes(path, data);

            var cfg = new Config("") { ToolTimeoutSec = 5 };
            string result = ToolExecutor.Execute("read_file",
                Json.ToString(new Dictionary<string, object> { ["path"] = path }), cfg);
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));

            string content = Json.AsString(d.ContainsKey("content") ? d["content"] : "");
            Assert.Contains("名前=太郎", content);
            Assert.Contains("都市=東京", content);
        }

        [Fact]
        public void EditWorksWithJapaneseText()
        {
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "ja.txt");
            File.WriteAllText(path, "名前=太郎\n都市=東京\n", new UTF8Encoding(false));

            string result = Edit(path, "都市=東京", "都市=大阪");
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.False(d.ContainsKey("error"), result);

            string text = File.ReadAllText(path);
            Assert.Contains("名前=太郎", text);
            Assert.Contains("都市=大阪", text);
            Assert.DoesNotContain("東京", text);
        }

        [Fact]
        public void EditKeepsShiftJisEncoding()
        {
            // Shift-JIS のファイルを編集しても、Shift-JIS のまま書き戻す。
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "sjis.txt");
            byte[] data = new byte[]
            {
                0x96, 0xbc, 0x91, 0x4f, 0x3d, 0x91, 0xbe, 0x98, 0x59, 0x0a,  // 名前=太郎
                0x93, 0x73, 0x8e, 0x73, 0x3d, 0x93, 0x8c, 0x8b, 0x9e, 0x0a,  // 都市=東京
            };
            File.WriteAllBytes(path, data);

            string result = Edit(path, "都市=東京", "都市=大阪");
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.False(d.ContainsKey("error"), result);

            byte[] after = File.ReadAllBytes(path);
            // Shift-JIS のまま(UTF-8 に変わっていない)。
            // 「大阪」の Shift-JIS は 91E5 8DE3。
            Assert.Contains((byte)0x91, after);
            Assert.Contains((byte)0xe5, after);
            Assert.DoesNotContain((byte)0xef, after);   // UTF-8 BOM ではない
        }

        [Fact]
        public void EditHandlesBomPrefixedUtf8()
        {
            // BOM 付き UTF-8 でも編集できる。
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "bom.txt");
            File.WriteAllText(path, "名前=太郎\n", new UTF8Encoding(true));

            string result = Edit(path, "名前=太郎", "名前=次郎");
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.False(d.ContainsKey("error"), result);

            string text = File.ReadAllText(path);
            Assert.Contains("名前=次郎", text);
        }

        [Fact]
        public void ReadFileReadsUtf8Japanese()
        {
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "ja.txt");
            File.WriteAllText(path, "名前=太郎\n都市=東京\n", new UTF8Encoding(false));

            var cfg = new Config("") { ToolTimeoutSec = 5 };
            string result = ToolExecutor.Execute("read_file",
                Json.ToString(new Dictionary<string, object> { ["path"] = path }), cfg);
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            string content = Json.AsString(d["content"]);

            Assert.Contains("名前=太郎", content);
            Assert.Contains("都市=東京", content);
        }

        [Fact]
        public void ReadFileReadsUtf8BomJapanese()
        {
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "bom.txt");
            File.WriteAllText(path, "名前=太郎\n", new UTF8Encoding(true));

            var cfg = new Config("") { ToolTimeoutSec = 5 };
            string result = ToolExecutor.Execute("read_file",
                Json.ToString(new Dictionary<string, object> { ["path"] = path }), cfg);
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            string content = Json.AsString(d["content"]);

            Assert.Contains("名前=太郎", content);
            // BOM は本文に残さない
            Assert.True(content.IndexOf('\uFEFF') < 0, "the BOM was kept in the content");
        }

        [Fact]
        public void ReadFileReadsUtf16Le()
        {
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "u16.txt");
            File.WriteAllText(path, "名前=太郎\n", Encoding.Unicode);

            var cfg = new Config("") { ToolTimeoutSec = 5 };
            string result = ToolExecutor.Execute("read_file",
                Json.ToString(new Dictionary<string, object> { ["path"] = path }), cfg);
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));

            Assert.Contains("名前=太郎", Json.AsString(d["content"]));
        }

        [Fact]
        public void ReadFileReadsShiftJisHalfWidthKatakana()
        {
            // 半角カナ(0xB1 = 'ｱ')も読める。
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "kana.txt");
            File.WriteAllBytes(path, new byte[] { 0xB1, 0xB2, 0xB3, 0x0A });   // ｱｲｳ

            var cfg = new Config("") { ToolTimeoutSec = 5 };
            string result = ToolExecutor.Execute("read_file",
                Json.ToString(new Dictionary<string, object> { ["path"] = path }), cfg);
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));

            Assert.Contains("ｱｲｳ", Json.AsString(d["content"]));
        }

        [Fact]
        public void ReadFileReadsAsciiWithoutMisdetecting()
        {
            // ASCII は UTF-8 として読む(Shift-JIS と誤判定しない)。
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "a.txt");
            File.WriteAllText(path, "hello world\n", new UTF8Encoding(false));

            var cfg = new Config("") { ToolTimeoutSec = 5 };
            string result = ToolExecutor.Execute("read_file",
                Json.ToString(new Dictionary<string, object> { ["path"] = path }), cfg);
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));

            Assert.Equal("hello world\n", Json.AsString(d["content"]));
        }

        [Fact]
        public void WriteFileKeepsShiftJisWhenOverwriting()
        {
            // 既にある Shift-JIS のファイルを上書きしても、Shift-JIS のまま。
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "sjis.txt");
            byte[] data = new byte[]
            {
                0x96, 0xbc, 0x91, 0x4f, 0x3d, 0x91, 0xbe, 0x98, 0x59, 0x0a,
            };
            File.WriteAllBytes(path, data);

            var cfg = new Config("") { ToolTimeoutSec = 5 };
            Dictionary<string, object> a = new();
            a["path"] = path;
            a["content"] = "名前=次郎\n";
            string result = ToolExecutor.Execute("write_file", Json.ToString(a), cfg);
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.False(d.ContainsKey("error"), result);

            byte[] after = File.ReadAllBytes(path);
            // 「次郎」の Shift-JIS は 8E9F 9859 なので、UTF-8 のバイト列ではない。
            Assert.DoesNotContain((byte)0xE5, after);   // UTF-8 の「名」の先頭
            // 読み直して正しいこと
            string back = TextEncoding.Decode(after);
            Assert.Contains("名前=次郎", back);
        }

        [Fact]
        public void WriteFileCreatesUtf8ForNewFiles()
        {
            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "new.txt");

            var cfg = new Config("") { ToolTimeoutSec = 5 };
            Dictionary<string, object> a = new();
            a["path"] = path;
            a["content"] = "名前=太郎\n";
            ToolExecutor.Execute("write_file", Json.ToString(a), cfg);

            byte[] after = File.ReadAllBytes(path);
            Assert.Equal((byte)0xE5, after[0]);   // UTF-8 の「名」の先頭
        }

        // ---- プロキシ ----

        static string ShellWithProxy(Config cfg, string cmd)
        {
            return ToolExecutor.Execute("shell",
                Json.ToString(new Dictionary<string, object> { ["cmd"] = cmd }), cfg);
        }

        [Fact]
        public void ShellPassesTheProxyUrlToTheCommand()
        {
            // tau の proxyUrl が、shell から見える環境変数になる。
            var cfg = new Config("") { ToolTimeoutSec = 5, ProxyUrl = "http://proxy.example:3128" };
            string cmd = OperatingSystem.IsWindows()
                ? "echo %HTTPS_PROXY%"
                : "echo $HTTPS_PROXY";
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(
                Json.Parse(ShellWithProxy(cfg, cmd)));

            Assert.Equal("http://proxy.example:3128", Json.AsString(d["stdout"]).Trim());
        }

        [Fact]
        public void ShellPutsCredentialsIntoTheProxyUrl()
        {
            var cfg = new Config("")
            {
                ToolTimeoutSec = 5,
                ProxyUrl = "http://proxy.example:3128",
                ProxyUser = "alice",
                ProxyPass = "secret",
            };
            string cmd = OperatingSystem.IsWindows()
                ? "echo %HTTP_PROXY%"
                : "echo $HTTP_PROXY";
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(
                Json.Parse(ShellWithProxy(cfg, cmd)));

            Assert.Equal("http://alice:secret@proxy.example:3128",
                Json.AsString(d["stdout"]).Trim());
        }

        [Fact]
        public void ShellEscapesSpecialCharactersInCredentials()
        {
            var cfg = new Config("")
            {
                ToolTimeoutSec = 5,
                ProxyUrl = "http://proxy.example:3128",
                ProxyUser = "a@b",
                ProxyPass = "p:w",
            };
            string cmd = OperatingSystem.IsWindows()
                ? "echo %HTTP_PROXY%"
                : "echo $HTTP_PROXY";
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(
                Json.Parse(ShellWithProxy(cfg, cmd)));

            // @ と : はエスケープされる(URL の区切りと衝突しない)
            Assert.Equal("http://a%40b:p%3Aw@proxy.example:3128",
                Json.AsString(d["stdout"]).Trim());
        }

        [Fact]
        public void ShellPrefersTheToolProxyUrl()
        {
            // shell 専用の設定があれば、そちらを使う(LLM は直接のまま)。
            var cfg = new Config("")
            {
                ToolTimeoutSec = 5,
                ProxyUrl = "http://llm-proxy.example:3128",
                ToolProxyUrl = "http://tool-proxy.example:8080",
            };
            string cmd = OperatingSystem.IsWindows()
                ? "echo %HTTPS_PROXY%"
                : "echo $HTTPS_PROXY";
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(
                Json.Parse(ShellWithProxy(cfg, cmd)));

            Assert.Equal("http://tool-proxy.example:8080", Json.AsString(d["stdout"]).Trim());
        }

        [Fact]
        public void ShellKeepsLoopbackOutOfTheProxy()
        {
            var cfg = new Config("") { ToolTimeoutSec = 5, ProxyUrl = "http://proxy.example:3128" };
            string cmd = OperatingSystem.IsWindows()
                ? "echo %NO_PROXY%"
                : "echo $NO_PROXY";
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(
                Json.Parse(ShellWithProxy(cfg, cmd)));

            Assert.Contains("127.0.0.1", Json.AsString(d["stdout"]));
            Assert.Contains("localhost", Json.AsString(d["stdout"]));
        }

        [Fact]
        public void ShellDisablesTheProxyWhenAsked()
        {
            // useSystemProxy=false で proxyUrl も空なら、明示的に無効にする。
            var cfg = new Config("") { ToolTimeoutSec = 5, UseSystemProxy = false, ProxyUrl = "" };
            string cmd = OperatingSystem.IsWindows()
                ? "echo [%NO_PROXY%][%no_proxy%]"
                : "echo [$NO_PROXY][$no_proxy]";
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(
                Json.Parse(ShellWithProxy(cfg, cmd)));

            Assert.Equal("[*][*]", Json.AsString(d["stdout"]).Trim());
        }


        [Fact]
        public void ShellDoesNotTouchTheEnvironmentWhenNoProxyIsSet()
        {
            // 何も設定していなければ、利用者の環境変数をそのまま使う。
            var cfg = new Config("") { ToolTimeoutSec = 5, UseSystemProxy = true, ProxyUrl = "" };

            string key = "TAU_PROXY_PROBE_TEST";
            string cmd = OperatingSystem.IsWindows()
                ? "echo %" + key + "%"
                : "echo $" + key;
            Environment.SetEnvironmentVariable(key, "inherited");
            try
            {
                Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(
                    Json.Parse(ShellWithProxy(cfg, cmd)));
                Assert.Equal("inherited", Json.AsString(d["stdout"]).Trim());
            }
            finally
            {
                Environment.SetEnvironmentVariable(key, null);
            }
        }

        [Fact]
        public void ListDirToolEnablesOnlyListDir()
        {
            var cfg = new Config("") { ListDirTool = true };
            List<object> defs = ToolExecutor.Definitions(cfg);
            var names = new List<string>();
            foreach (object o in defs)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                Dictionary<string, object> fn = d != null && d.ContainsKey("function")
                    ? d["function"] as Dictionary<string, object> : null;
                if (fn != null) names.Add(Json.AsString(fn["name"]));
            }

            Assert.Contains("list_dir", names);
            // curl は有効にならない
            Assert.DoesNotContain("curl", names);
        }

        [Fact]
        public void ListDirIsRejectedWhenDisabled()
        {
            var cfg = new Config("");
            string result = ToolExecutor.Execute("list_dir",
                Json.ToString(new Dictionary<string, object> { ["path"] = "." }), cfg);

            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.True(d.ContainsKey("error"), result);
        }

        [Fact]
        public void ShellExposesThePathToThisProgram()
        {
            // shell から自分自身(tau)を呼べるよう、TAU_EXE を渡す。
            var cfg = new Config("") { ToolTimeoutSec = 5 };
            string cmd = OperatingSystem.IsWindows()
                ? "echo [%TAU_EXE%]"
                : "echo [$TAU_EXE]";
            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(
                Json.Parse(ShellWithProxy(cfg, cmd)));

            string value = Json.AsString(d["stdout"]).Trim();
            // 単一ファイルの tau なら tau(.exe)、テストでは dotnet が入る。
            // どちらでも「何かのパス」が入っていることを確かめる。
            Assert.NotEqual("[]", value);
            Assert.True(value.Length > 3, "TAU_EXE is empty: " + value);
        }

        [Fact]
        public void CurlIsOffByDefault()
        {
            var cfg = new Config("");
            List<object> defs = ToolExecutor.Definitions(cfg);
            var names = new List<string>();
            foreach (object o in defs)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                Dictionary<string, object> fn = d != null && d.ContainsKey("function")
                    ? d["function"] as Dictionary<string, object> : null;
                if (fn != null) names.Add(Json.AsString(fn["name"]));
            }

            Assert.DoesNotContain("curl", names);
            Assert.DoesNotContain("list_dir", names);
        }

        [Fact]
        public void CurlToolEnablesOnlyCurl()
        {
            var cfg = new Config("") { CurlTool = true };
            List<object> defs = ToolExecutor.Definitions(cfg);
            var names = new List<string>();
            foreach (object o in defs)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                Dictionary<string, object> fn = d != null && d.ContainsKey("function")
                    ? d["function"] as Dictionary<string, object> : null;
                if (fn != null) names.Add(Json.AsString(fn["name"]));
            }

            Assert.Contains("curl", names);
            // list_dir は有効にならない
            Assert.DoesNotContain("list_dir", names);
        }

        [Fact]
        public void ExtraToolsStillEnablesBoth()
        {
            var cfg = new Config("") { ExtraTools = true };
            List<object> defs = ToolExecutor.Definitions(cfg);
            var names = new List<string>();
            foreach (object o in defs)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                Dictionary<string, object> fn = d != null && d.ContainsKey("function")
                    ? d["function"] as Dictionary<string, object> : null;
                if (fn != null) names.Add(Json.AsString(fn["name"]));
            }

            Assert.Contains("curl", names);
            Assert.Contains("list_dir", names);
        }

        [Fact]
        public void CurlIsRejectedWhenDisabled()
        {
            var cfg = new Config("");
            string result = ToolExecutor.Execute("curl",
                Json.ToString(new Dictionary<string, object>
                {
                    ["url"] = "http://127.0.0.1:1/",
                }), cfg);

            Dictionary<string, object> d = Assert.IsType<Dictionary<string, object>>(Json.Parse(result));
            Assert.True(d.ContainsKey("error"), result);
        }

        [Fact]
        public void EditIsSentToTheModel()
        {
            var cfg = new Config("");
            List<object> defs = ToolExecutor.Definitions(cfg);
            var names = new List<string>();
            foreach (object o in defs)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                Dictionary<string, object> fn = d != null && d.ContainsKey("function")
                    ? d["function"] as Dictionary<string, object> : null;
                if (fn != null) names.Add(Json.AsString(fn["name"]));
            }

            Assert.Contains("edit", names);
            Assert.Contains("write_file", names);
            Assert.Contains("shell", names);
        }
    }
}
