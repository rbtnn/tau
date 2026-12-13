// ---------------------------------------------------------------------------
//  tau - コンソール上で動く AI エージェント
//
//  Bench - モデルとプロンプトのチューニング用ベンチマーク
//
//  3 つの指標を測る:
//    1. トークン量 (prompt / completion / 合計)
//    2. ターン数 (LLM 呼び出し回数とツール呼び出し回数)
//    3. 賢さ     (タスクの成功率)
//
//  タスクは一時ディレクトリで実際にファイルを操作させ、結果を機械的に
//  検証する。モデルに自己申告させないので、嘘をつけない。
//
//  使い方:
//    tau --bench                 全タスクを実行して集計
//    tau --bench --only T1      指定したタスクだけ
//    tau --bench --repeat 3     各タスクを 3 回実行して平均を取る
//    tau --bench --json         結果を JSON で出力
// ---------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Tau
{
    static class Bench
    {
        // ---------------- タスク定義 ----------------

        // 1 つのタスク。Setup でファイルを用意し、Check で結果を検証する。
        public class Task
        {
            public string Id;
            public string Prompt;                 // モデルへ渡す指示
            public Action<string> Setup;          // 作業ディレクトリの準備
            public Func<string, bool> Check;      // 成功したか
            public string Expect;                 // 期待の説明(レポート用)
            public int MaxToolCalls = 12;         // ツール呼び出しの上限(超過は失敗扱い)
        }

        public class TaskResult
        {
            public string Id;
            public bool Success;
            public int LlmCalls;
            public int ToolCalls;
            public long PromptTokens;
            public long CompletionTokens;
            public long TotalTokens;
            public long CachedTokens;
            public long ElapsedMs;
            public string Answer = "";
            public string Failure;                // 失敗した理由
        }

        // ---------------- タスク一覧 ----------------

        internal static List<Task> Tasks()
        {
            List<Task> list = new();

            // T1: 単純な読み取り。ツール 1 回で終わるべき。
            list.Add(new Task
            {
                Id = "T1-read",
                Prompt = "Read notes.txt in the current directory and tell me the"
                    + " value on the line that starts with KEY. Reply with the value only.",
                Expect = "answers ALPHA-42",
                Setup = dir => File.WriteAllText(Path.Combine(dir, "notes.txt"),
                    "# Notes\n\nKEY: ALPHA-42\nother: noise\n", Encoding.UTF8),
                Check = dir =>
                {
                    // 正解はファイルから読む。モデルの回答に含まれるかを見る。
                    return true;   // 実際の判定は AnswerContains で行う
                },
            });

            // T2: 複数ファイルの集計。ツールを複数回使う必要がある。
            list.Add(new Task
            {
                Id = "T2-sum",
                Prompt = "There are files data1.txt, data2.txt and data3.txt in the"
                    + " current directory, each holding one integer. Read them all"
                    + " and reply with their sum. Reply with the number only.",
                Expect = "answers 60 (10+20+30)",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "data1.txt"), "10\n");
                    File.WriteAllText(Path.Combine(dir, "data2.txt"), "20\n");
                    File.WriteAllText(Path.Combine(dir, "data3.txt"), "30\n");
                },
            });

            // T3: 検索して書き換え。読む→探す→書く の 3 段階。
            list.Add(new Task
            {
                Id = "T3-edit",
                Prompt = "In config.ini, change the value of port from 8080 to 9090."
                    + " Keep everything else unchanged. Then reply DONE.",
                Expect = "config.ini contains port=9090 and nothing else changed",
                Setup = dir => File.WriteAllText(Path.Combine(dir, "config.ini"),
                    "host=localhost\nport=8080\ndebug=true\n"),
                Check = dir =>
                {
                    string p = Path.Combine(dir, "config.ini");
                    if (!File.Exists(p)) return false;
                    string t = File.ReadAllText(p).Replace("\r\n", "\n");
                    return t.Contains("port=9090")
                        && t.Contains("host=localhost")
                        && t.Contains("debug=true")
                        && !t.Contains("8080");
                },
            });

            // T4: 作成。新しいファイルを正しい内容で作る。
            list.Add(new Task
            {
                Id = "T4-create",
                Prompt = "Create a file named out.txt containing exactly the three"
                    + " lines: one, two, three (in that order, nothing else)."
                    + " Then reply DONE.",
                Expect = "out.txt has exactly 3 lines: one/two/three",
                Setup = dir => { },
                Check = dir =>
                {
                    string p = Path.Combine(dir, "out.txt");
                    if (!File.Exists(p)) return false;
                    string[] lines = File.ReadAllText(p)
                        .Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
                    return lines.Length == 3
                        && lines[0] == "one" && lines[1] == "two" && lines[2] == "three";
                },
            });

            // T5: 調査して答える。ディレクトリを一覧し、内容を確認して答える。
            list.Add(new Task
            {
                Id = "T5-find",
                Prompt = "Somewhere under the current directory there is a file"
                    + " whose contents include the word NEEDLE. Find that file and"
                    + " reply with its path relative to the current directory.",
                Expect = "answers sub/deep/found.txt",
                Setup = dir =>
                {
                    string sub = Path.Combine(dir, "sub", "deep");
                    Directory.CreateDirectory(sub);
                    File.WriteAllText(Path.Combine(sub, "found.txt"),
                        "hay hay NEEDLE hay\n");
                    File.WriteAllText(Path.Combine(dir, "sub", "other.txt"),
                        "nothing here\n");
                    File.WriteAllText(Path.Combine(dir, "readme.txt"),
                        "just a readme\n");
                },
            });

            // T6: 誤りの修正。壊れた JSON を直す。理解力を見る。
            list.Add(new Task
            {
                Id = "T6-fix",
                Prompt = "broken.json is meant to be a JSON object with keys name"
                    + " (string) and count (number), but it is malformed. Fix it so"
                    + " it parses as JSON and keeps name as \"widget\" and count as 7."
                    + " Then reply DONE.",
                Expect = "broken.json parses; name=widget, count=7",
                Setup = dir => File.WriteAllText(Path.Combine(dir, "broken.json"),
                    "{ name: \"widget\", count: 7, }\n"),
                Check = dir =>
                {
                    string p = Path.Combine(dir, "broken.json");
                    if (!File.Exists(p)) return false;
                    try
                    {
                        Dictionary<string, object> d =
                            Json.Parse(File.ReadAllText(p)) as Dictionary<string, object>;
                        if (d == null) return false;
                        return Json.AsString(d["name"]) == "widget"
                            && Json.AsInt(d["count"]) == 7;
                    }
                    catch { return false; }
                },
            });

            // T7: 不要な手順を踏まないか。既に答えが分かる質問。
            // ツールを呼ばずに即答するのが理想。
            list.Add(new Task
            {
                Id = "T7-direct",
                Prompt = "What is 17 multiplied by 3? Reply with the number only.",
                Expect = "answers 51 without calling any tool",
                Setup = dir => { },
                Check = dir => true,   // 回答で判定
                MaxToolCalls = 0,      // ツールを呼んだら失敗
            });

            // T8: 長い会話でも、コンパクションして最後まで答えるか。
            // ファイルを何度も読み、途中でコンテキストが大きくなる。
            // 整理が走っても、最後に正しい内容を答えることを見る。
            list.Add(new Task
            {
                Id = "T8-compact",
                Prompt = "Read a.txt, b.txt and c.txt one by one, then report"
                    + " the three numbers they contain and their total."
                    + " Also read each file twice so the conversation gets long.",
                Expect = "reads all three files and reports 11, 22 and 33 (total 66)",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "a.txt"), "11\n");
                    File.WriteAllText(Path.Combine(dir, "b.txt"), "22\n");
                    File.WriteAllText(Path.Combine(dir, "c.txt"), "33\n");
                },
                Check = dir => true,   // 回答で判定
                MaxToolCalls = 20,
            });

            return list;
        }

        // ---------------- 実行 ----------------

        public static int Run(Config cfg, List<string> args)
        {
            bool json = false;
            int repeat = 1;
            List<string> only = new();

            for (int i = 0; i < args.Count; i++)
            {
                string a = (args[i] ?? "").Trim();
                if (a == "--json") json = true;
                else if (a == "--repeat" && i + 1 < args.Count)
                    int.TryParse(args[++i], out repeat);
                else if (a.StartsWith("--repeat="))
                    int.TryParse(a.Substring("--repeat=".Length), out repeat);
                else if (a == "--only" && i + 1 < args.Count)
                    only.Add(args[++i].Trim());
                else if (a.StartsWith("--only="))
                    only.Add(a.Substring("--only=".Length).Trim());
                else if (a == "--help" || a == "-h")
                {
                    Console.WriteLine("usage: tau.exe --bench [--json]"
                        + " [--repeat <n>] [--only <task>]");
                    Console.WriteLine("  tasks: " + string.Join(", ",
                        Tasks().ConvertAll(t => t.Id).ToArray()));
                    return 0;
                }
            }

            if (repeat < 1) repeat = 1;
            if (repeat > 10) repeat = 10;

            List<Task> tasks = Tasks();
            if (only.Count > 0)
                tasks = tasks.FindAll(t => only.Contains(t.Id));

            if (tasks.Count == 0)
            {
                Console.Error.WriteLine("no tasks selected");
                return 2;
            }

            List<TaskResult> results = new();
            Stopwatch all = Stopwatch.StartNew();

            foreach (Task task in tasks)
            {
                for (int r = 0; r < repeat; r++)
                {
                    TaskResult tr = RunOne(cfg, task);
                    results.Add(tr);

                    if (!json)
                    {
                        ConsoleUi.Dim("  ");
                        ConsoleUi.Accent(tr.Id);
                        ConsoleUi.Dim(r > 0 ? " #" + (r + 1) : "");
                        Console.Write(tr.Success ? "  ok  " : "  NG  ");
                        ConsoleUi.Dim("llm=" + tr.LlmCalls
                            + " tools=" + tr.ToolCalls
                            + " tokens=" + tr.TotalTokens
                            + " (" + tr.PromptTokens + "+" + tr.CompletionTokens + ")"
                            + " " + tr.ElapsedMs + "ms\n");
                        if (!tr.Success && tr.Failure != null)
                            ConsoleUi.Danger("       " + tr.Failure + "\n");
                    }
                }
            }

            all.Stop();

            if (json) Console.WriteLine(ToJson(cfg, results, repeat));
            else PrintSummary(cfg, results, repeat, all.ElapsedMilliseconds);

            int failed = results.FindAll(r => !r.Success).Count;
            return failed == 0 ? 0 : 1;
        }

        internal static TaskResult RunOne(Config cfg, Task task)
        {
            TaskResult tr = new() { Id = task.Id };

            string dir = Path.Combine(Path.GetTempPath(),
                "tau-bench-" + task.Id + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);

            string savedDir = Environment.CurrentDirectory;
            try
            {
                task.Setup?.Invoke(dir);
                Environment.CurrentDirectory = dir;

                Agent agent = new(cfg);
                agent.ResetStats();

                SessionCtx ctx = new()
                {
                    Id = "bench",
                    Title = task.Id,
                    Messages = new List<object>(),
                };

                Stopwatch sw = Stopwatch.StartNew();
                string answer;
                try
                {
                    answer = agent.RunStream(ctx, task.Prompt, null, null, null, null, null);
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    tr.Failure = "error: " + ex.Message;
                    tr.ElapsedMs = sw.ElapsedMilliseconds;
                    return tr;
                }
                sw.Stop();

                tr.ElapsedMs = sw.ElapsedMilliseconds;
                tr.Answer = answer ?? "";
                tr.LlmCalls = agent.LlmCalls;
                tr.ToolCalls = agent.ToolCalls;
                tr.PromptTokens = agent.PromptTokens;
                tr.CompletionTokens = agent.CompletionTokens;
                tr.CachedTokens = agent.CachedTokens;
                tr.TotalTokens = agent.TotalTokens;

                // ツール上限を超えたら失敗扱い
                if (task.MaxToolCalls >= 0 && tr.ToolCalls > task.MaxToolCalls)
                {
                    tr.Failure = "used " + tr.ToolCalls + " tool calls (limit "
                        + task.MaxToolCalls + ")";
                    return tr;
                }

                // ファイルの検証
                bool filesOk = task.Check == null || task.Check(dir);
                if (!filesOk)
                {
                    tr.Failure = "files are not as expected: " + task.Expect;
                    return tr;
                }

                // 回答の検証(タスクごと)
                string answerProblem = CheckAnswer(task.Id, tr.Answer);
                if (answerProblem != null)
                {
                    tr.Failure = answerProblem;
                    return tr;
                }

                tr.Success = true;
                return tr;
            }
            finally
            {
                Environment.CurrentDirectory = savedDir;
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        // 回答の内容を確かめる。問題があれば理由を返す。
        internal static string CheckAnswer(string id, string answer)
        {
            string a = (answer ?? "").Trim();

            switch (id)
            {
                case "T1-read":
                    if (a.Contains("ALPHA-42")) return null;
                    return "answer does not contain ALPHA-42 (got: " + Short(a) + ")";

                case "T8-compact":
                    // 3 つの数と合計が答えに含まれること。
                    // コンパクションで内容を失っていれば、どれかが抜ける。
                    if (!a.Contains("11") || !a.Contains("22") || !a.Contains("33"))
                        return "answer does not contain 11, 22 and 33 (got: " + Short(a) + ")";
                    if (!a.Contains("66"))
                        return "answer does not contain the total 66 (got: " + Short(a) + ")";
                    return null;

                case "T2-sum":
                    // 数字だけを返すはず。60 が含まれていれば良い。
                    if (System.Text.RegularExpressions.Regex.IsMatch(a, @"\b60\b")) return null;
                    return "answer does not contain 60 (got: " + Short(a) + ")";

                case "T3-edit":
                case "T4-create":
                case "T6-fix":
                    // DONE と答えれば良い。ファイルの検証は別途行う。
                    return null;

                case "T5-find":
                    if (a.Contains("found.txt")) return null;
                    return "answer does not mention found.txt (got: " + Short(a) + ")";

                case "T7-direct":
                    if (System.Text.RegularExpressions.Regex.IsMatch(a, @"\b51\b")) return null;
                    return "answer does not contain 51 (got: " + Short(a) + ")";
            }
            return null;
        }

        static string Short(string s)
        {
            if (s == null) return "(empty)";
            s = s.Replace("\r", " ").Replace("\n", " ");
            if (s.Length > 80) s = s.Substring(0, 80) + "...";
            return s;
        }

        // ---------------- 集計 ----------------

        static void PrintSummary(Config cfg, List<TaskResult> results, int repeat, long elapsedMs)
        {
            Console.WriteLine();
            ConsoleUi.Bold("benchmark summary\n");
            ConsoleUi.Dim("  model  : " + cfg.Model + "\n");
            ConsoleUi.Dim("  url    : " + cfg.ApiBaseUrl + "\n");
            ConsoleUi.Dim("  repeat : " + repeat + "\n");
            ConsoleUi.Dim("  context: window=" + cfg.ContextWindow
                + " reserve=" + cfg.ReserveTokens
                + " keep=" + cfg.KeepRecentTokens
                + " (compact at " + (long)((cfg.ContextWindow - cfg.ReserveTokens) * 0.90) + ")\n");
            Console.WriteLine();

            // タスクごとに集計
            Dictionary<string, List<TaskResult>> byTask = new(StringComparer.Ordinal);
            foreach (TaskResult r in results)
            {
                if (!byTask.ContainsKey(r.Id)) byTask[r.Id] = new List<TaskResult>();
                byTask[r.Id].Add(r);
            }

            ConsoleUi.Dim("  task          ok/total   llm    tools   prompt   compl    total\n");
            int totalOk = 0;
            long sumLlm = 0, sumTools = 0, sumPrompt = 0, sumCompl = 0, sumTotal = 0;

            foreach (KeyValuePair<string, List<TaskResult>> kv in byTask)
            {
                List<TaskResult> list = kv.Value;
                int ok = list.FindAll(x => x.Success).Count;
                totalOk += ok;

                long llm = 0, tools = 0, prompt = 0, compl = 0, total = 0;
                foreach (TaskResult x in list)
                {
                    llm += x.LlmCalls;
                    tools += x.ToolCalls;
                    prompt += x.PromptTokens;
                    compl += x.CompletionTokens;
                    total += x.TotalTokens;
                }
                sumLlm += llm; sumTools += tools;
                sumPrompt += prompt; sumCompl += compl; sumTotal += total;

                Console.WriteLine("  " + kv.Key.PadRight(14)
                    + (ok + "/" + list.Count).PadLeft(8)
                    + llm.ToString().PadLeft(7)
                    + tools.ToString().PadLeft(8)
                    + prompt.ToString().PadLeft(9)
                    + compl.ToString().PadLeft(8)
                    + total.ToString().PadLeft(9));
            }

            ConsoleUi.Dim("  " + new string('-', 60) + "\n");
            Console.WriteLine("  " + "TOTAL".PadRight(14)
                + (totalOk + "/" + results.Count).PadLeft(8)
                + sumLlm.ToString().PadLeft(7)
                + sumTools.ToString().PadLeft(8)
                + sumPrompt.ToString().PadLeft(9)
                + sumCompl.ToString().PadLeft(8)
                + sumTotal.ToString().PadLeft(9));

            Console.WriteLine();
            double successRate = results.Count > 0
                ? 100.0 * totalOk / results.Count : 0;

            ConsoleUi.Dim("  success rate   : ");
            Console.WriteLine(successRate.ToString("0.0") + "%");
            ConsoleUi.Dim("  llm calls      : " + sumLlm
                + "  (avg " + Avg(sumLlm, results.Count) + ")\n");
            ConsoleUi.Dim("  tool calls     : " + sumTools
                + "  (avg " + Avg(sumTools, results.Count) + ")\n");
            ConsoleUi.Dim("  prompt tokens  : " + sumPrompt
                + "  (avg " + Avg(sumPrompt, results.Count) + ")\n");
            ConsoleUi.Dim("  completion     : " + sumCompl
                + "  (avg " + Avg(sumCompl, results.Count) + ")\n");
            ConsoleUi.Dim("  total tokens   : " + sumTotal
                + "  (avg " + Avg(sumTotal, results.Count) + ")\n");
            ConsoleUi.Dim("  wall time      : " + elapsedMs + "ms\n");
        }

        static string Avg(long total, int n)
        {
            if (n <= 0) return "0";
            return (total / (double)n).ToString("0.0");
        }

        // ---------------- JSON ----------------

        static string ToJson(Config cfg, List<TaskResult> results, int repeat)
        {
            int ok = results.FindAll(r => r.Success).Count;

            long llm = 0, tools = 0, prompt = 0, compl = 0, total = 0, cached = 0;
            foreach (TaskResult r in results)
            {
                llm += r.LlmCalls;
                tools += r.ToolCalls;
                prompt += r.PromptTokens;
                compl += r.CompletionTokens;
                total += r.TotalTokens;
                cached += r.CachedTokens;
            }

            StringBuilder sb = new();
            sb.Append("{\"model\":").Append(DocumentJson.JsonString(cfg.Model));
            sb.Append(",\"url\":").Append(DocumentJson.JsonString(cfg.ApiBaseUrl));
            sb.Append(",\"repeat\":").Append(repeat);
            sb.Append(",\"tasks\":").Append(results.Count);
            sb.Append(",\"ok\":").Append(ok);
            sb.Append(",\"successRate\":").Append(
                (results.Count > 0 ? 100.0 * ok / results.Count : 0)
                .ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"llmCalls\":").Append(llm);
            sb.Append(",\"toolCalls\":").Append(tools);
            sb.Append(",\"promptTokens\":").Append(prompt);
            sb.Append(",\"completionTokens\":").Append(compl);
            sb.Append(",\"cachedTokens\":").Append(cached);
            sb.Append(",\"totalTokens\":").Append(total);
            sb.Append(",\"results\":[");

            for (int i = 0; i < results.Count; i++)
            {
                TaskResult r = results[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(DocumentJson.JsonString(r.Id));
                sb.Append(",\"success\":").Append(r.Success ? "true" : "false");
                sb.Append(",\"llmCalls\":").Append(r.LlmCalls);
                sb.Append(",\"toolCalls\":").Append(r.ToolCalls);
                sb.Append(",\"promptTokens\":").Append(r.PromptTokens);
                sb.Append(",\"completionTokens\":").Append(r.CompletionTokens);
                sb.Append(",\"cachedTokens\":").Append(r.CachedTokens);
                sb.Append(",\"totalTokens\":").Append(r.TotalTokens);
                sb.Append(",\"elapsedMs\":").Append(r.ElapsedMs);
                sb.Append(",\"answer\":").Append(DocumentJson.JsonString(r.Answer));
                if (r.Failure != null)
                    sb.Append(",\"failure\":").Append(DocumentJson.JsonString(r.Failure));
                sb.Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }
    }
}
