using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Tau;
using Xunit;

namespace Tau.Tests
{
    // ベンチマークのタスク定義と判定。
    //
    // 実モデルは呼ばない。モックで「正しく解くモデル」と
    // 「間違えるモデル」を用意し、判定が機能することを確かめる。
    [Collection("env")]
    public class BenchTests : IDisposable
    {
        readonly MockLlm llm;

        public BenchTests()
        {
            llm = new MockLlm();
        }

        public void Dispose()
        {
            llm.Dispose();
        }

        Config Cfg(bool allowTools = true)
        {
            Config c = new("");
            c.ApiBaseUrl = llm.Url;
            c.SecretKey = "k";
            c.Model = "mock";
            c.AllowTools = allowTools;
            c.EmitReasoning = false;
            c.UseSystemProxy = false;
            c.MaxToolsPerTurn = 8;
            c.ContextWindow = 200000;
            c.ReserveTokens = 20000;
            c.KeepRecentTokens = 40000;
            return c;
        }

        [Fact]
        public void TasksAreWellDefined()
        {
            List<Bench.Task> tasks = Bench.Tasks();

            Assert.NotEmpty(tasks);
            var ids = new HashSet<string>();
            foreach (Bench.Task t in tasks)
            {
                Assert.False(string.IsNullOrWhiteSpace(t.Id));
                Assert.False(string.IsNullOrWhiteSpace(t.Prompt));
                Assert.False(string.IsNullOrWhiteSpace(t.Expect));
                Assert.True(ids.Add(t.Id), "duplicate task id: " + t.Id);
            }
        }

        [Fact]
        public void DirectTaskForbidsToolCalls()
        {
            // T7 はツールを呼ばずに即答するのが理想。呼んだら失敗。
            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T7-direct");
            Assert.NotNull(t);
            Assert.Equal(0, t.MaxToolCalls);
        }

        [Theory]
        [InlineData("T1-read", "ALPHA-42", null)]
        [InlineData("T1-read", "unknown", "does not contain ALPHA-42")]
        [InlineData("T2-sum", "60", null)]
        [InlineData("T2-sum", "The sum is 60.", null)]
        [InlineData("T2-sum", "600", "does not contain 60")]
        [InlineData("T5-find", "sub/deep/found.txt", null)]
        [InlineData("T5-find", "readme.txt", "does not mention found.txt")]
        [InlineData("T7-direct", "51", null)]
        [InlineData("T7-direct", "17*3=51", null)]
        [InlineData("T7-direct", "52", "does not contain 51")]
        public void AnswerChecks(string id, string answer, string expectedProblem)
        {
            string problem = Bench.CheckAnswer(id, answer);
            if (expectedProblem == null) Assert.Null(problem);
            else Assert.Contains(expectedProblem, problem);
        }

        [Fact]
        public void AnswerChecksAreLenientAboutWording()
        {
            // 数字は語の境界で見る。600 は 60 と誤判定しない。
            Assert.NotNull(Bench.CheckAnswer("T2-sum", "600"));
            // 「sum is 60」のような説明も通す。
            Assert.Null(Bench.CheckAnswer("T2-sum", "The sum of the three files is 60."));
        }

        // ---------------- 実行 ----------------

        [Fact]
        public void CorrectModelPassesTheReadTask()
        {
            // notes.txt を読み、KEY の値を答える。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                    list.Add(MockLlm.ToolCall("c1", "read_file", "{\"path\":\"notes.txt\"}"));
                else
                {
                    string got = MockLlm.LastToolContent(req);
                    int i = got.IndexOf("KEY:", StringComparison.Ordinal);
                    string v = i >= 0 ? got.Substring(i + 4).Trim().Split('\n')[0].Trim() : "?";
                    list.Add(new Dictionary<string, object> { ["content"] = v });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T1-read");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
            Assert.Equal(2, r.LlmCalls);   // 読む指示 + 回答
            Assert.Equal(1, r.ToolCalls);
        }

        [Fact]
        public void WrongAnswerFailsTheTask()
        {
            // 正しいツール呼び出しはするが、回答が違う。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                    list.Add(MockLlm.ToolCall("c1", "read_file", "{\"path\":\"notes.txt\"}"));
                else
                    list.Add(new Dictionary<string, object> { ["content"] = "WRONG" });
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T1-read");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("ALPHA-42", r.Failure);
        }

        [Fact]
        public void ToolLimitIsEnforced()
        {
            // T7 はツール禁止。呼んだら失敗。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                    list.Add(MockLlm.ToolCall("c1", "shell", "{\"cmd\":\"echo hi\"}"));
                else
                    list.Add(new Dictionary<string, object> { ["content"] = "51" });
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T7-direct");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("tool calls", r.Failure);
        }

        [Fact]
        public void EditTaskChecksTheFileOnDisk()
        {
            // ファイルを実際に書き換えさせる。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                    list.Add(MockLlm.ToolCall("c1", "read_file", "{\"path\":\"config.ini\"}"));
                else if (n == 1)
                {
                    string got = MockLlm.LastToolContent(req);
                    string fixedText = got.Replace("8080", "9090");
                    list.Add(MockLlm.ToolCall("c2", "write_file",
                        Json.ToString(new Dictionary<string, object>
                        {
                            ["path"] = "config.ini",
                            ["content"] = fixedText,
                        })));
                }
                else list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T3-edit");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void CreateTaskChecksTheFileContents()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                    list.Add(MockLlm.ToolCall("c1", "write_file",
                        Json.ToString(new Dictionary<string, object>
                        {
                            ["path"] = "out.txt",
                            ["content"] = "one\ntwo\nthree\n",
                        })));
                else list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T4-create");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void CreateTaskFailsWhenTheFileIsWrong()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                    list.Add(MockLlm.ToolCall("c1", "write_file",
                        Json.ToString(new Dictionary<string, object>
                        {
                            ["path"] = "out.txt",
                            ["content"] = "one\ntwo\n",
                        })));
                else list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T4-create");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("not as expected", r.Failure);
        }

        [Fact]
        public void TokenUsageIsRecorded()
        {
            // usage を返すモックで、トークン数が記録されること。
            llm.SendUsage = true;
            llm.UsagePrompt = 1000;
            llm.UsageCompletion = 200;
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "51" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T7-direct");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
            Assert.True(r.PromptTokens > 0);
            Assert.True(r.TotalTokens > 0);
        }

        // ---- プログラム作成のタスク ----

        [Fact]
        public void ProgramTaskFailsWhenNoScriptIsWritten()
        {
            // 何も書かなければ失敗する(空のまま DONE と言うだけでは通さない)
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T9-program");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("files are not as expected", r.Failure);
        }

        [Fact]
        public void ProgramTaskFailsWhenTheScriptIsWrong()
        {
            // 動かないスクリプトを書いたら失敗する。
            // Python がある環境では実行して確かめるので、内容だけでは通らない。
            string script = "print('FizzBuzz')\nprint('Fizz')\nprint('Buzz')\n";
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                    list.Add(MockLlm.ToolCall("c1", "write_file",
                        "{\"path\":\"fizzbuzz.py\",\"content\":"
                        + Json.ToString(script) + "}"));
                else
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T9-program");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("files are not as expected", r.Failure);
        }

        [Fact]
        public void ProgramTaskPassesWhenTheScriptIsCorrect()
        {
            // 正しいスクリプトなら通る。
            string script =
                "for i in range(1, 16):\n"
                + "    if i % 15 == 0:\n"
                + "        print('FizzBuzz')\n"
                + "    elif i % 3 == 0:\n"
                + "        print('Fizz')\n"
                + "    elif i % 5 == 0:\n"
                + "        print('Buzz')\n"
                + "    else:\n"
                + "        print(i)\n";
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                    list.Add(MockLlm.ToolCall("c1", "write_file",
                        "{\"path\":\"fizzbuzz.py\",\"content\":"
                        + Json.ToString(script) + "}"));
                else
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T9-program");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void DebugTaskFailsWhenTheBugIsNotFixed()
        {
            // 触らなければ失敗する(最初の calc.py は 30 を出す)。
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T10-debug");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("files are not as expected", r.Failure);
        }

        [Fact]
        public void DebugTaskPassesWhenTheBugIsFixed()
        {
            string fixedScript =
                "total = 0\n"
                + "for i in range(1, 6):\n"
                + "    total += i * i\n"
                + "print(total)\n";
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                    list.Add(MockLlm.ToolCall("c1", "write_file",
                        "{\"path\":\"calc.py\",\"content\":"
                        + Json.ToString(fixedScript) + "}"));
                else
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T10-debug");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        // ---- 複雑なプログラム作成のタスク ----

        // 1 つの write_file 呼び出しでファイルを書いて DONE を返すモック。
        static Func<Dictionary<string, object>, IEnumerable<Dictionary<string, object>>>
            WriteThenDone(string path, string content)
        {
            return req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> args = new();
                    args["path"] = path;
                    args["content"] = content;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(args)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };
        }

        [Fact]
        public void CliTaskFailsWithoutTheScript()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T11-cli");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("files are not as expected", r.Failure);
        }

        [Fact]
        public void CliTaskPassesWithAConformingScript()
        {
            string script =
                "import sys\n"
                + "if len(sys.argv) < 2:\n"
                + "    print('usage=stats.py <csv>', file=sys.stderr)\n"
                + "    sys.exit(2)\n"
                + "rows = []\n"
                + "with open(sys.argv[1]) as f:\n"
                + "    next(f)\n"
                + "    for line in f:\n"
                + "        line = line.strip()\n"
                + "        if not line: continue\n"
                + "        n, s = line.split(',')\n"
                + "        rows.append((n, int(s)))\n"
                + "print('count=' + str(len(rows)))\n"
                + "print('mean=%.2f' % (sum(s for _, s in rows) / len(rows)))\n"
                + "print('max=' + max(rows, key=lambda r: r[1])[0])\n";

            string csv = "name,score\nalice,10\nbob,30\ncarol,20\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "stats.py";
                    a["content"] = script;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "data.csv";
                    a["content"] = csv;
                    list.Add(MockLlm.ToolCall("c2", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T11-cli");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void CliTaskFailsWhenTheExitCodeIsWrong()
        {
            // 引数なしでも 0 で終わるスクリプトは失敗。
            string script =
                "import sys\n"
                + "if len(sys.argv) < 2:\n"
                + "    print('usage=stats.py <csv>', file=sys.stderr)\n"
                + "    sys.exit(0)\n"
                + "rows = []\n"
                + "with open(sys.argv[1]) as f:\n"
                + "    next(f)\n"
                + "    for line in f:\n"
                + "        line = line.strip()\n"
                + "        if not line: continue\n"
                + "        n, s = line.split(',')\n"
                + "        rows.append((n, int(s)))\n"
                + "print('count=' + str(len(rows)))\n"
                + "print('mean=%.2f' % (sum(s for _, s in rows) / len(rows)))\n"
                + "print('max=' + max(rows, key=lambda r: r[1])[0])\n";

            string csv = "name,score\nalice,10\nbob,30\ncarol,20\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "stats.py";
                    a["content"] = script;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "data.csv";
                    a["content"] = csv;
                    list.Add(MockLlm.ToolCall("c2", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T11-cli");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void ClassTaskFailsWithoutTheModule()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T12-class");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("files are not as expected", r.Failure);
        }

        [Fact]
        public void MultifileTaskFailsWhenOnlyOneBugIsFixed()
        {
            // helpers.py だけ直しても、shapes.py が直っていなければ失敗。
            llm.Reply = WriteThenDone("helpers.py",
                "def round2(x):\n    return round(x, 2)\n");

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T13-multifile");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void MultifileTaskPassesWhenAllBugsAreFixed()
        {
            // 3 ファイルを順に書き換える。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "helpers.py";
                    a["content"] = "def round2(x):\n    return round(x, 2)\n";
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "shapes.py";
                    a["content"] = "from helpers import round2\n\n"
                        + "def rectangle(w, h):\n    return w * h\n\n"
                        + "def circle(r):\n    return 3.14159 * r * r\n";
                    list.Add(MockLlm.ToolCall("c2", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T13-multifile");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void ProxyTaskExposesTheProxyUrlToTheShell()
        {
            // shell から HTTPS_PROXY が見えること。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "echo %HTTPS_PROXY%" : "echo $HTTPS_PROXY";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object>
                    {
                        ["content"] = "http://127.0.0.1:9/",
                    });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T16-proxy");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void CrlfTaskFailsWhenNothingIsEdited()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T17-crlf");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("files are not as expected", r.Failure);
        }

        [Fact]
        public void CrlfTaskPassesWhenEditedWithEditTool()
        {
            // edit は CRLF を保つ。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "settings.ini";
                    a["oldText"] = "timeout=30";
                    a["newText"] = "timeout=60";
                    list.Add(MockLlm.ToolCall("c1", "edit", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T17-crlf");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void CrlfTaskFailsWhenTheEditToolWritesLf()
        {
            // write_file で全体を LF で書き直すと失敗する。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "settings.ini";
                    a["content"] = "host=example\ntimeout=60\nretries=3\n";
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T17-crlf");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void CrlfCreateTaskFailsWhenTheFileIsLf()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "run.bat";
                    a["content"] = "echo hello\npause\n";
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T18-crlf-create");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void CrlfCreateTaskPassesWithCrlf()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "run.bat";
                    a["content"] = "echo hello\r\npause\r\n";
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T18-crlf-create");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void JapaneseTaskFailsWhenNothingIsEdited()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T14-japanese");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("files are not as expected", r.Failure);
        }

        [Fact]
        public void JapaneseTaskPassesWhenBothFilesAreEditedInPlace()
        {
            // 2 ファイルを edit で書き換える(文字コードはそのまま)。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                string path = n == 0 ? "message_sjis.txt"
                    : n == 1 ? "message_utf8.txt" : null;

                if (path != null)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = path;
                    a["oldText"] = "東京";
                    a["newText"] = "大阪";
                    list.Add(MockLlm.ToolCall("c" + n, "edit", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T14-japanese");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }
    }
}
