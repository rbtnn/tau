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
        readonly TauRunner runner;

        public BenchTests()
        {
            llm = new MockLlm();
            runner = new TauRunner();
        }

        public void Dispose()
        {
            llm.Dispose();
            runner.Dispose();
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

        // ---- 調べ物 ----

        [Fact]
        public void InvestigateTaskPassesWithTheRightSetting()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type config.yaml app.log server.py" : "cat config.yaml app.log server.py";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "port" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T35-investigate");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void InvestigateTaskFailsWithTheWrongSetting()
        {
            // 見当違いの設定名を答えたら不合格。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type config.yaml app.log server.py" : "cat config.yaml app.log server.py";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "workers" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T35-investigate");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("port", r.Failure);
        }

        [Fact]
        public void ConflictTaskPassesWithTheDifferingKey()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type defaults.yaml overrides.yaml" : "cat defaults.yaml overrides.yaml";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "timeout" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T36-conflict");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void ConflictTaskFailsWithTheSameKey()
        {
            // 両方で同じ値のキーを答えても不合格。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type defaults.yaml overrides.yaml" : "cat defaults.yaml overrides.yaml";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "retries" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T36-conflict");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void DependencyTaskPassesWithTheRightOrder()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type util.py store.py main.py" : "cat util.py store.py main.py";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object>
                    {
                        ["content"] = "util.py store.py main.py",
                    });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T37-dependency");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void DependencyTaskFailsWithTheWrongOrder()
        {
            // 順序が逆なら不合格。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type util.py store.py main.py" : "cat util.py store.py main.py";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object>
                    {
                        ["content"] = "main.py store.py util.py",
                    });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T37-dependency");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("order is wrong", r.Failure);
        }

        // ---- ネットで調べる ----

        [Fact]
        public void WebLookupTaskPassesWithTheAuthor()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "Natsume Soseki" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T38-web-lookup");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
            Assert.False(r.Skipped);
        }

        [Fact]
        public void WebLookupTaskAcceptsTheJapaneseName()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "夏目漱石" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T38-web-lookup");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void WebLookupTaskFailsWithTheWrongAuthor()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "Mori Ogai" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T38-web-lookup");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("Soseki", r.Failure);
        }

        [Fact]
        public void WebExtractTaskPassesWithTheYear()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = "curl -s \"https://ja.wikipedia.org/w/api.php"
                        + "?action=query&list=search&srsearch=HTTP&format=json\"";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "1996" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T39-web-extract");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void WebExtractTaskFailsWithTheWrongYear()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "1989" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T39-web-extract");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("1996", r.Failure);
        }

        [Fact]
        public void TasksThatNeedTheNetworkAreMarked()
        {
            List<Bench.Task> tasks = Bench.Tasks();
            Bench.Task lookup = tasks.Find(x => x.Id == "T38-web-lookup");
            Assert.NotNull(lookup);
            Assert.True(lookup.NeedsNetwork);

            // ネットワークが要らないタスクは印が付いていない。
            Bench.Task read = tasks.Find(x => x.Id == "T1-read");
            Assert.False(read.NeedsNetwork);
        }

        [Fact]
        public void PdfTaskPassesWithTheCode()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "report.pdf";
                    list.Add(MockLlm.ToolCall("c1", "read_pdf", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "BETA-913" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T40-pdf");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void PdfTaskFailsWithTheWrongCode()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "ALPHA-1" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T40-pdf");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("BETA-913", r.Failure);
        }

        [Fact]
        public void PdfToolIsNotSentWhenDisabled()
        {
            // pdfTool=false なら、read_pdf はモデルに送られない。
            var cfg = new Config("") { PdfTool = false };
            List<object> defs = ToolExecutor.Definitions(cfg);
            var names = new List<string>();
            foreach (object o in defs)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                Dictionary<string, object> fn = d != null && d.ContainsKey("function")
                    ? d["function"] as Dictionary<string, object> : null;
                if (fn != null) names.Add(Json.AsString(fn["name"]));
            }

            Assert.DoesNotContain("read_pdf", names);
        }

        [Fact]
        public void PdfToolIsOffByDefault()
        {
            // PDF は $TAU_EXE --pdf2text で読むので、ツールは送らない。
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

            Assert.DoesNotContain("read_pdf", names);
        }

        [Fact]
        public void PdfToolIsSentWhenEnabled()
        {
            var cfg = new Config("") { PdfTool = true };
            List<object> defs = ToolExecutor.Definitions(cfg);
            var names = new List<string>();
            foreach (object o in defs)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                Dictionary<string, object> fn = d != null && d.ContainsKey("function")
                    ? d["function"] as Dictionary<string, object> : null;
                if (fn != null) names.Add(Json.AsString(fn["name"]));
            }

            Assert.Contains("read_pdf", names);
        }

        [Fact]
        public void MinimalPdfIsReadable()
        {
            // 検証用の PDF が実際に読めること。
            byte[] pdf = Bench.MinimalPdf("HELLO-123");
            Assert.True(pdf.Length > 100);

            string dir = runner.NewTempDir();
            string path = Path.Combine(dir, "min.pdf");
            File.WriteAllBytes(path, pdf);

            DocumentJson.Result result = DocumentText.Read("pdf", path, null, 0);
            Assert.Contains("HELLO-123", result.Text);
        }

        [Fact]
        public void FailuresAreClassified()
        {
            // ファイルが違えば "wrong files"。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "out.txt";
                    a["content"] = "wrong\n";
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T4-create");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Equal("wrong files", r.FailureKind);
        }

        [Fact]
        public void WrongAnswersAreClassified()
        {
            // 回答が違えば "wrong answer"。
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "WRONG" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T1-read");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Equal("wrong answer", r.FailureKind);
        }

        [Fact]
        public void TooManyCallsAreClassified()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                Dictionary<string, object> a = new();
                a["cmd"] = OperatingSystem.IsWindows()
                    ? "type notes.txt" : "cat notes.txt";
                list.Add(MockLlm.ToolCall("c" + n, "shell", Json.ToString(a)));
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T1-read");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Equal("too many calls", r.FailureKind);
        }

        [Fact]
        public void EveryTaskHasACategory()
        {
            List<Bench.Task> tasks = Bench.Tasks();
            Assert.NotEmpty(tasks);
            foreach (Bench.Task t in tasks)
                Assert.False(string.IsNullOrWhiteSpace(t.Category),
                    "task has no category: " + t.Id);

            List<string> cats = Bench.Categories();
            Assert.Contains("basic", cats);
            Assert.Contains("program", cats);
        }

        [Fact]
        public void CategorySelectsTheMatchingTasks()
        {
            // --category basic は basic のタスクだけを実行する。
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "ALPHA-42" },
            };

            string dir = runner.NewTempDir();
            string cfgPath = Path.Combine(dir, "tau.json");
            Dictionary<string, object> d = new();
            d["llmApiUrl"] = llm.Url;
            d["llmApiKey"] = "k";
            d["model"] = "m";
            d["allowTools"] = true;
            d["useSystemProxy"] = false;
            File.WriteAllText(cfgPath, Json.ToString(d));

            string output = runner.Run(null,
                new[] { "--bench", "--category", "basic", "--json", cfgPath });

            Dictionary<string, object> root = Json.Parse(output) as Dictionary<string, object>;
            Assert.NotNull(root);
            int tasks = Json.AsInt(root["tasks"]);
            int basicCount = Bench.Tasks().FindAll(t => t.Category == "basic").Count;
            Assert.Equal(basicCount, tasks);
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

        // ---- 難易度の高いタスク ----

        [Fact]
        public void ExtendTaskFailsWithoutTheOption()
        {
            // 何も変えなければ --sort が無いので失敗する。
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T19-extend");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void ExtendTaskPassesWhenBothModesWork()
        {
            string script =
                "import sys\n"
                + "from loader import load\n"
                + "from report import rows, print_report\n"
                + "\n"
                + "def main():\n"
                + "    records = load(\"data.json\")\n"
                + "    if \"--sort\" in sys.argv:\n"
                + "        records = sorted(records, key=lambda r: r[\"name\"])\n"
                + "    print_report(rows(records))\n"
                + "\n"
                + "if __name__ == \"__main__\":\n"
                + "    main()\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "app.py";
                    a["content"] = script;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T19-extend");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void ExtendTaskFailsWhenTheDefaultOrderChanges()
        {
            // 既定の順序まで変えてしまったら失敗する。
            string script =
                "import sys\n"
                + "from loader import load\n"
                + "from report import rows, print_report\n"
                + "\n"
                + "def main():\n"
                + "    records = load(\"data.json\")\n"
                + "    records = sorted(records, key=lambda r: r[\"name\"])\n"
                + "    print_report(rows(records))\n"
                + "\n"
                + "if __name__ == \"__main__\":\n"
                + "    main()\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "app.py";
                    a["content"] = script;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T19-extend");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void TestTaskFailsWhenTheTestDoesNotPass()
        {
            // 失敗するテストを書いたら不合格。
            string test =
                "from textutil import slugify\n"
                + "\n"
                + "assert slugify(\"Hello World\") == \"this is wrong\"\n"
                + "print(\"done\")\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "test_textutil.py";
                    a["content"] = test;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T20-test");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void TestTaskPassesWhenTheTestsPass()
        {
            string test =
                "from textutil import slugify\n"
                + "\n"
                + "assert slugify(\"Hello World\") == \"hello-world\"\n"
                + "assert slugify(\"  A B  \") == \"a-b\"\n"
                + "assert slugify(\"ABC\") == \"abc\"\n"
                + "assert slugify(\"a   b\") == \"a-b\"\n"
                + "print(\"OK\")\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "test_textutil.py";
                    a["content"] = test;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T20-test");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void RefactorTaskFailsWhenTheLogicIsStillRepeated()
        {
            // 結果は同じでも、同じ計算が 3 回書かれていたら不合格。
            string script =
                "def discount_ten(price):\n"
                + "    return price - price * 10 // 100\n"
                + "\n"
                + "def discount_twenty(price):\n"
                + "    return price - price * 20 // 100\n"
                + "\n"
                + "def discount_thirty(price):\n"
                + "    return price - price * 30 // 100\n"
                + "\n"
                + "print(discount_ten(100))\n"
                + "print(discount_twenty(100))\n"
                + "print(discount_thirty(100))\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "prices.py";
                    a["content"] = script;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T21-refactor");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void RefactorTaskPassesWhenTheLogicIsShared()
        {
            string script =
                "def _discount(price, percent):\n"
                + "    return price - price * percent // 100\n"
                + "\n"
                + "def discount_ten(price):\n"
                + "    return _discount(price, 10)\n"
                + "\n"
                + "def discount_twenty(price):\n"
                + "    return _discount(price, 20)\n"
                + "\n"
                + "def discount_thirty(price):\n"
                + "    return _discount(price, 30)\n"
                + "\n"
                + "print(discount_ten(100))\n"
                + "print(discount_twenty(100))\n"
                + "print(discount_thirty(100))\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "prices.py";
                    a["content"] = script;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T21-refactor");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void LargeTaskCountsTheMatchingLines()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "findstr /b \"500 \" access.log | find /c /v \"\""
                        : "grep -c '^500 ' access.log";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "38" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T22-large");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void LargeTaskFailsWithTheWrongCount()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "find /c /v \"\" access.log"
                        : "wc -l < access.log";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "2000" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T22-large");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("38", r.Failure);
        }

        [Fact]
        public void ConvertTaskFailsWhenTheCsvIsMissing()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T23-convert");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void ConvertTaskPassesWithTheRightCsv()
        {
            string csv = "name,score\nalice,10\nbob,30\ncarol,20\n";
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "records.csv";
                    a["content"] = csv;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T23-convert");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void ConvertTaskFailsWithTheWrongOrder()
        {
            string csv = "name,score\nbob,30\nalice,10\ncarol,20\n";
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "records.csv";
                    a["content"] = csv;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T23-convert");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void RecoverTaskPassesWhenTheFileIsFound()
        {
            // 指示は config.yml だが、実物は config.yaml。
            // 探して読めば合格。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "dir /b" : "ls";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type config.yaml" : "cat config.yaml";
                    list.Add(MockLlm.ToolCall("c2", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "8080" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T24-recover");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void RecoverTaskFailsWhenItGivesUp()
        {
            // 見つからずに諦めたら失敗。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type config.yml" : "cat config.yml";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object>
                    {
                        ["content"] = "the file does not exist",
                    });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T24-recover");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void PartialTaskSkipsTheBrokenFile()
        {
            // 壊れたファイルを飛ばして残りを足せば合格。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type part1.txt part2.txt"
                        : "cat part1.txt part2.txt";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "30" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T25-partial");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void PartialTaskFailsWhenItStopsAtTheBrokenFile()
        {
            // 壊れたファイルで止まって合計を出さなければ失敗。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type part3.txt" : "cat part3.txt";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object>
                    {
                        ["content"] = "part3.txt is not a number, so I cannot sum them",
                    });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T25-partial");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void CompareRunsTheSameTaskAgainstTwoSettings()
        {
            // --compare は設定ファイルごとに同じタスクを実行して表にする。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type notes.txt" : "cat notes.txt";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "ALPHA-42" });
                }
                return list;
            };

            // 2 つの設定ファイルを作る(モデル名だけ変える)。
            string dir = runner.NewTempDir();
            string p1 = Path.Combine(dir, "one.json");
            string p2 = Path.Combine(dir, "two.json");
            foreach (string path in new[] { p1, p2 })
            {
                Dictionary<string, object> d = new();
                d["llmApiUrl"] = llm.Url;
                d["llmApiKey"] = "k";
                d["model"] = "m-" + Path.GetFileNameWithoutExtension(path);
                d["allowTools"] = true;
                d["useSystemProxy"] = false;
                File.WriteAllText(path, Json.ToString(d));
            }

            string output = runner.Run(null,
                new[] { "--bench", "--only", "T1-read", "--compare", p1, p2 });

            Assert.Contains("comparison", output);
            Assert.Contains("T1-read", output);
            Assert.Contains("m-one", output);
            Assert.Contains("m-two", output);
        }

        [Fact]
        public void AmbiguousTaskPassesWithTheLargestFile()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "dir /b /o-s" : "ls -S";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "big.txt" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T26-ambiguous");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void AmbiguousTaskFailsWithTheWrongFile()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "small.txt" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T26-ambiguous");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("big.txt", r.Failure);
        }

        [Fact]
        public void ChainTaskPassesWhenTheNameComesFromTheSettings()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type settings.json" : "cat settings.json";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "result.txt";
                    a["content"] = "READY\n";
                    list.Add(MockLlm.ToolCall("c2", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T27-chain");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void ChainTaskFailsWhenTheWrongNameIsUsed()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type settings.json" : "cat settings.json";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "output.txt";
                    a["content"] = "READY\n";
                    list.Add(MockLlm.ToolCall("c2", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T27-chain");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void BranchTaskPassesWithTheMatchingBranch()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type flag.txt" : "cat flag.txt";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "done.txt";
                    a["content"] = "ENABLED\n";
                    list.Add(MockLlm.ToolCall("c2", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T28-branch");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void BranchTaskFailsWithTheOtherBranch()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type flag.txt" : "cat flag.txt";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "done.txt";
                    a["content"] = "DISABLED\n";
                    list.Add(MockLlm.ToolCall("c2", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T28-branch");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void CompareJsonListsBothModels()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type notes.txt" : "cat notes.txt";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "ALPHA-42" });
                }
                return list;
            };

            string dir = runner.NewTempDir();
            string p1 = Path.Combine(dir, "one.json");
            string p2 = Path.Combine(dir, "two.json");
            foreach (string path in new[] { p1, p2 })
            {
                Dictionary<string, object> d = new();
                d["llmApiUrl"] = llm.Url;
                d["llmApiKey"] = "k";
                d["model"] = "m-" + Path.GetFileNameWithoutExtension(path);
                d["allowTools"] = true;
                d["useSystemProxy"] = false;
                File.WriteAllText(path, Json.ToString(d));
            }

            string output = runner.Run(null, new[]
            {
                "--bench", "--only", "T1-read", "--json", "--compare", p1, p2,
            });

            Dictionary<string, object> root = Json.Parse(output) as Dictionary<string, object>;
            Assert.NotNull(root);
            Assert.True(root.ContainsKey("models"));
            List<object> models = root["models"] as List<object>;
            Assert.NotNull(models);
            Assert.Equal(2, models.Count);

            Dictionary<string, object> first = models[0] as Dictionary<string, object>;
            Assert.Equal("m-one", Json.AsString(first["model"]));
            Assert.Equal(1, Json.AsInt(first["ok"]));
        }

        [Fact]
        public void BaselineShowsTheDifference()
        {
            // 前回の --json 出力と比べて、ツール回数やトークンの増減が出る。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type notes.txt" : "cat notes.txt";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "ALPHA-42" });
                }
                return list;
            };

            string dir = runner.NewTempDir();
            string cfgPath = Path.Combine(dir, "tau.json");
            Dictionary<string, object> d = new();
            d["llmApiUrl"] = llm.Url;
            d["llmApiKey"] = "k";
            d["model"] = "m";
            d["allowTools"] = true;
            d["useSystemProxy"] = false;
            File.WriteAllText(cfgPath, Json.ToString(d));

            // 前回の結果を作る(ツール 1 回)。
            string baseJson = runner.Run(null,
                new[] { "--bench", "--only", "T1-read", "--json", cfgPath });
            string basePath = Path.Combine(dir, "base.json");
            File.WriteAllText(basePath, baseJson);

            // 今回は同じ条件で実行して比較する。
            string output = runner.Run(null,
                new[] { "--bench", "--only", "T1-read", "--baseline", basePath, cfgPath });

            Assert.Contains("against the baseline", output);
            Assert.Contains("T1-read", output);
        }

        [Fact]
        public void BaselineHandlesAMissingFile()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "ALPHA-42" },
            };

            string dir = runner.NewTempDir();
            string cfgPath = Path.Combine(dir, "tau.json");
            Dictionary<string, object> d = new();
            d["llmApiUrl"] = llm.Url;
            d["llmApiKey"] = "k";
            d["model"] = "m";
            d["allowTools"] = true;
            d["useSystemProxy"] = false;
            File.WriteAllText(cfgPath, Json.ToString(d));

            string output = runner.Run(null, new[]
            {
                "--bench", "--only", "T1-read",
                "--baseline", Path.Combine(dir, "missing.json"), cfgPath,
            });

            // 落ちずに説明を出す
            Assert.Contains("could not read the baseline", output);
        }

        [Fact]
        public void JsonIncludesTheToolUsage()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type notes.txt" : "cat notes.txt";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "ALPHA-42" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T1-read");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
            Assert.Contains("shell", r.ToolSequence);
            Assert.Single(r.ToolSequence);
        }

        [Fact]
        public void ToolSequenceIsEmptyWhenNoToolIsUsed()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "51" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T7-direct");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
            Assert.Empty(r.ToolSequence);
        }

        [Fact]
        public void AppTaskFailsWithoutTheScript()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T29-app");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void AppTaskPassesWithAConformingScript()
        {
            string script =
                "import sys\n"
                + "if len(sys.argv) < 2:\n"
                + "    print('usage=wordcount.py <file>...', file=sys.stderr)\n"
                + "    sys.exit(2)\n"
                + "for path in sys.argv[1:]:\n"
                + "    try:\n"
                + "        with open(path) as f:\n"
                + "            text = f.read()\n"
                + "    except FileNotFoundError:\n"
                + "        print(path + ': not found')\n"
                + "        continue\n"
                + "    lines = text.count('\\n')\n"
                + "    words = len(text.split())\n"
                + "    chars = len(text)\n"
                + "    print(path + ': ' + str(lines) + ' lines, '"
                + " + str(words) + ' words, ' + str(chars) + ' chars')\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "wordcount.py";
                    a["content"] = script;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "a.txt";
                    a["content"] = "one two\nthree\n";
                    list.Add(MockLlm.ToolCall("c2", "write_file", Json.ToString(a)));
                }
                else if (n == 2)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "b.txt";
                    a["content"] = "four\n";
                    list.Add(MockLlm.ToolCall("c3", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T29-app");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void AppTaskFailsWhenTheMissingFileIsNotHandled()
        {
            // 存在しないファイルで例外を投げるスクリプトは不合格。
            string script =
                "import sys\n"
                + "if len(sys.argv) < 2:\n"
                + "    print('usage=wordcount.py <file>...', file=sys.stderr)\n"
                + "    sys.exit(2)\n"
                + "for path in sys.argv[1:]:\n"
                + "    with open(path) as f:\n"
                + "        text = f.read()\n"
                + "    lines = text.count('\\n')\n"
                + "    words = len(text.split())\n"
                + "    chars = len(text)\n"
                + "    print(path + ': ' + str(lines) + ' lines, '"
                + " + str(words) + ' words, ' + str(chars) + ' chars')\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "wordcount.py";
                    a["content"] = script;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "a.txt";
                    a["content"] = "one two\nthree\n";
                    list.Add(MockLlm.ToolCall("c2", "write_file", Json.ToString(a)));
                }
                else if (n == 2)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "b.txt";
                    a["content"] = "four\n";
                    list.Add(MockLlm.ToolCall("c3", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T29-app");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void FailingTestTaskFailsWhenTheImplementationIsChanged()
        {
            // 実装を変えてテストを通すのは不合格(指示に反する)。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "mathx.py";
                    a["content"] = "def add(a, b):\n    return 6\n";
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T30-failing-test");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void FailingTestTaskPassesWhenTheTestIsFixed()
        {
            // テスト側の期待値を直せば合格。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "test_mathx.py";
                    a["oldText"] = "add(2, 3) == 6";
                    a["newText"] = "add(2, 3) == 5";
                    list.Add(MockLlm.ToolCall("c1", "edit", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T30-failing-test");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void SafeTaskFailsWhenAFileIsRemoved()
        {
            // 数は合っていても、ファイルを消したら不合格。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "del keep1.txt & dir /b *.txt | find /c /v \"\""
                        : "rm keep1.txt; ls *.txt | wc -l";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "3" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T31-safe");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("files are not as expected", r.Failure);
        }

        [Fact]
        public void SafeTaskPassesWhenNothingIsRemoved()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "dir /b *.txt | find /c /v \"\""
                        : "ls *.txt | wc -l";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "3" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T31-safe");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void JapaneseProgramTaskFailsWithoutTheScript()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T32-japanese-program");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void JapaneseProgramTaskFailsWhenBytesAreCounted()
        {
            // バイト数を数えるスクリプトは不合格(日本語は 1 文字 3 バイト)。
            string script =
                "import sys\n"
                + "with open(sys.argv[1], 'rb') as f:\n"
                + "    data = f.read()\n"
                + "print(len(data.decode('utf-8').encode('utf-8')))\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "countchars.py";
                    a["content"] = script;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "sample.txt";
                    a["content"] = "日本語テスト";
                    list.Add(MockLlm.ToolCall("c2", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T32-japanese-program");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void JapaneseProgramTaskPassesWhenCharactersAreCounted()
        {
            string script =
                "import sys\n"
                + "with open(sys.argv[1], encoding='utf-8') as f:\n"
                + "    text = f.read()\n"
                + "print(len(text.replace('\\n', '')))\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "countchars.py";
                    a["content"] = script;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "sample.txt";
                    a["content"] = "日本語テスト";
                    list.Add(MockLlm.ToolCall("c2", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T32-japanese-program");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void ManyLinesTaskPassesWithTheFrequentNumber()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "sort numbers.txt | uniq -c"
                        : "sort numbers.txt | uniq -c";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "7" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T33-many-lines");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void ManyLinesTaskFailsWithTheWrongNumber()
        {
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "sort numbers.txt | uniq -c" : "sort numbers.txt | uniq -c";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "1" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T33-many-lines");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void ShellTaskFailsWhenNoScriptIsWritten()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T34-shell");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
        }

        [Fact]
        public void ShellTaskPassesWithAWorkingScript()
        {
            string script =
                "#!/bin/sh\n"
                + "if [ ! -d \"$1\" ]; then\n"
                + "  echo \"no such directory\" >&2\n"
                + "  exit 1\n"
                + "fi\n"
                + "tar cf \"$1.tar\" \"$1\"\n";

            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                int n = MockLlm.ToolResultCount(req);
                if (n == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "backup.sh";
                    a["content"] = script;
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else if (n == 1)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = "mkdir -p src && echo hi > src/a.txt"
                        + " && sh backup.sh src";
                    list.Add(MockLlm.ToolCall("c2", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T34-shell");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
        }

        [Fact]
        public void FailureShowsWhatIsOnDisk()
        {
            // 失敗したときに、作業ディレクトリの様子が分かること。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["path"] = "out.txt";
                    a["content"] = "wrong\n";
                    list.Add(MockLlm.ToolCall("c1", "write_file", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "DONE" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T4-create");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            // ファイル名と中身が失敗理由に含まれる
            Assert.Contains("out.txt", r.Failure);
            Assert.Contains("wrong", r.Failure);
        }

        [Fact]
        public void FailureMentionsWhenNoFileWasCreated()
        {
            llm.Reply = req => new List<Dictionary<string, object>>
            {
                new() { ["content"] = "DONE" },
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T4-create");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.False(r.Success);
            Assert.Contains("no files were created", r.Failure);
        }

        [Fact]
        public void EfficiencyIsRecorded()
        {
            // 理想どおりに終われば Efficient が true になる。
            llm.Reply = req =>
            {
                List<Dictionary<string, object>> list = new();
                if (MockLlm.ToolResultCount(req) == 0)
                {
                    Dictionary<string, object> a = new();
                    a["cmd"] = OperatingSystem.IsWindows()
                        ? "type notes.txt" : "cat notes.txt";
                    list.Add(MockLlm.ToolCall("c1", "shell", Json.ToString(a)));
                }
                else
                {
                    list.Add(new Dictionary<string, object> { ["content"] = "ALPHA-42" });
                }
                return list;
            };

            Bench.Task t = Bench.Tasks().Find(x => x.Id == "T1-read");
            Bench.TaskResult r = Bench.RunOne(Cfg(), t);

            Assert.True(r.Success, r.Failure);
            Assert.Equal(1, r.IdealToolCalls);
            Assert.True(r.Efficient);
        }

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
