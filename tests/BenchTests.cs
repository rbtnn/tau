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
    }
}
