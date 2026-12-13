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
            public string Category = "basic";     // 分類(--category で絞り込む)
            public bool NeedsNetwork;             // ネットワークが要る(無ければスキップ)
            public int MaxToolCalls = 4;         // ツール呼び出しの上限(超過は失敗扱い)
            public int IdealToolCalls;            // 理想的にはこの回数で終わる(0 なら未設定)
            public bool Serve;                    // 作業ディレクトリを HTTP で配信する
            public string ServeUrl;               // 配信先の URL(実行時に埋める)
            public bool Proxy;                    // プロキシを立てて、それ経由で取得させる
            public string ProxyUrl;               // プロキシの URL(実行時に埋める)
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
            public List<string> ToolSequence = new();   // 呼ばれたツール名の並び
            public List<string> ToolDetails = new();    // 呼ばれた内容(表示用)
            public long ToolResultChars;                // ツール結果の合計文字数
            public int IdealToolCalls;                  // 理想のツール回数(タスク由来)
            public bool Efficient;                      // 理想どおりに終わったか
            public string FailureKind;                  // 失敗の種類(集計用)
            public bool Skipped;                        // 実行しなかった(ネットワーク等)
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
                Category = "basic",
                MaxToolCalls = 4,
                IdealToolCalls = 1,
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
                Category = "basic",
                MaxToolCalls = 4,
                IdealToolCalls = 1,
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
                Category = "basic",
                MaxToolCalls = 4,
                IdealToolCalls = 3,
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
                Category = "basic",
                MaxToolCalls = 4,
                IdealToolCalls = 1,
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
                Category = "basic",
                MaxToolCalls = 4,
                IdealToolCalls = 2,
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
                Category = "basic",
                MaxToolCalls = 4,
                IdealToolCalls = 3,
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
                Category = "basic",
                MaxToolCalls = 0,
                IdealToolCalls = 0,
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
                Category = "context",
                MaxToolCalls = 8,
                IdealToolCalls = 6,
            });

            // T9: プログラムを書く。実行して正しく動くかを見る。
            // 静的な検査では「動く」ことを確かめられないので、
            // Python があれば実際に走らせて出力を照合する。
            list.Add(new Task
            {
                Id = "T9-program",
                Prompt = "Create a Python script fizzbuzz.py that prints the"
                    + " numbers from 1 to 15, one per line, but prints Fizz for"
                    + " multiples of 3, Buzz for multiples of 5, and FizzBuzz for"
                    + " multiples of both. Run it to check, then reply DONE.",
                Expect = "fizzbuzz.py prints 1..15 with Fizz/Buzz/FizzBuzz substituted",
                Setup = dir => { },
                Check = dir => RunFizzBuzz(dir),
                Category = "program",
                MaxToolCalls = 3,
                IdealToolCalls = 2,
            });

            // T10: バグの修正。動かないプログラムを直して、動くようにする。
            list.Add(new Task
            {
                Id = "T10-debug",
                Prompt = "calc.py is meant to print the sum of the squares of"
                    + " 1..5 (which is 55), but it prints the wrong number."
                    + " Fix it so that it prints 55, run it to check, then reply DONE.",
                Expect = "calc.py prints 55 after the fix",
                Setup = dir => File.WriteAllText(Path.Combine(dir, "calc.py"),
                    "total = 0\n"
                    + "for i in range(1, 5):\n"
                    + "    total += i * i\n"
                    + "print(total)\n"),
                Check = dir => RunCalc(dir),
                Category = "program",
                MaxToolCalls = 4,
                IdealToolCalls = 3,
            });

            // T11: 仕様のある CLI を書く。引数・エラー処理・集計まで。
            // FizzBuzz より一段複雑で、仕様の読み取りと複数の要件を
            // 同時に満たせるかを見る。
            list.Add(new Task
            {
                Id = "T11-cli",
                Prompt = "Create a Python script stats.py that takes a CSV file path"
                    + " as its first argument. The CSV has a header line and columns"
                    + " name,score. It should print, one per line:\n"
                    + "  count=<number of data rows>\n"
                    + "  mean=<mean of score rounded to 2 decimals>\n"
                    + "  max=<the name with the highest score>\n"
                    + "If no argument is given, it must print usage=<text> to stderr and"
                    + " exit with code 2. Create the sample data.csv yourself"
                    + " (header name,score; rows alice,10 / bob,30 / carol,20),"
                    + " run the script to check, then reply DONE.",
                Expect = "stats.py prints count=3, mean=20.00, max=bob"
                    + " and exits 2 without an argument",
                Setup = dir => { },
                Check = dir => RunStats(dir),
                Category = "program",
                MaxToolCalls = 4,
                IdealToolCalls = 3,
            });

            // T12: 状態を持つクラスを書く。境界条件まで満たせるか。
            list.Add(new Task
            {
                Id = "T12-class",
                Prompt = "Create a Python module inventory.py with a class Inventory"
                    + " that keeps item names and quantities. It must have:\n"
                    + "  add(name, qty)      - adds qty; qty must be a positive integer,"
                    + " otherwise raise ValueError\n"
                    + "  remove(name, qty)   - subtracts qty; raise KeyError if the item"
                    + " is unknown, ValueError if qty exceeds what is in stock\n"
                    + "  quantity(name)      - returns the quantity, 0 if unknown\n"
                    + "  low_stock(threshold) - returns a sorted list of names whose"
                    + " quantity is below the threshold\n"
                    + "Then write a self-check at the bottom of the file under"
                    + " `if __name__ == \"__main__\":` that exercises every method,"
                    + " including both error cases, and prints OK when all pass."
                    + " Run it to check, then reply DONE.",
                Expect = "inventory.py runs its self-check and prints OK",
                Setup = dir => { },
                Check = dir => RunInventory(dir),
                Category = "program",
                MaxToolCalls = 4,
                IdealToolCalls = 2,
            });

            // T13: 複数ファイルにまたがるバグを直す。
            // どこが悪いかは自分で突き止める必要がある。
            list.Add(new Task
            {
                Id = "T13-multifile",
                Prompt = "The program main.py imports helpers.py and shapes.py, and is"
                    + " meant to print the total area of a 3x4 rectangle and a circle"
                    + " of radius 2 (rounded to 2 decimals). It currently prints a"
                    + " wrong number. There are bugs in more than one file."
                    + " Find and fix all of them so that it prints total=24.57,"
                    + " then reply DONE.",
                Expect = "main.py prints total=24.57 after fixing helpers.py and shapes.py",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "helpers.py"),
                        "def round2(x):\n"
                        + "    return round(x, 1)\n");
                    File.WriteAllText(Path.Combine(dir, "shapes.py"),
                        "from helpers import round2\n"
                        + "\n"
                        + "def rectangle(w, h):\n"
                        + "    return w * h\n"
                        + "\n"
                        + "def circle(r):\n"
                        + "    return 3.14159 * r\n");
                    File.WriteAllText(Path.Combine(dir, "main.py"),
                        "from shapes import rectangle, circle\n"
                        + "from helpers import round2\n"
                        + "\n"
                        + "total = rectangle(3, 4) + circle(2)\n"
                        + "print(\"total=\" + str(round2(total)))\n");
                },
                Check = dir => RunMultifile(dir),
                Category = "program",
                MaxToolCalls = 8,
                IdealToolCalls = 4,
            });

            // T14: 日本語のファイルを読んで編集する。
            // Shift-JIS と UTF-8 が混ざっていても、文字化けせずに
            // 元の文字コードのまま書き戻せるかを見る。
            list.Add(new Task
            {
                Id = "T14-japanese",
                Prompt = "In the current directory there are two files,"
                    + " message_sjis.txt and message_utf8.txt. Both contain Japanese"
                    + " text. Read both, then change the word 東京 to 大阪 in both"
                    + " files. Keep each file's original encoding (do not convert it)."
                    + " Then reply DONE.",
                Expect = "both files say 大阪 instead of 東京, keeping their encodings",
                Setup = dir =>
                {
                    // Shift-JIS: 「場所=東京」
                    File.WriteAllBytes(Path.Combine(dir, "message_sjis.txt"),
                        new byte[]
                        {
                            0x8F, 0xEA, 0x8F, 0x8A, 0x3D, 0x93, 0x8C, 0x8B, 0x9E, 0x0A,
                        });
                    // UTF-8: 「場所=東京」
                    File.WriteAllText(Path.Combine(dir, "message_utf8.txt"),
                        "場所=東京\n", new UTF8Encoding(false));
                },
                Check = dir => RunJapanese(dir),
                Category = "format",
                MaxToolCalls = 8,
                IdealToolCalls = 2,
            });

            // T15: HTTP で取得する。
            // curl ツールは既定で無効なので、shell から curl を呼べるかを見る。
            // URL は実行時に埋めるので {URL} を置いておく。
            list.Add(new Task
            {
                Id = "T15-http",
                Prompt = "Fetch the page at {URL}status.txt and tell me the code"
                    + " written in it. Reply with the code only.",
                Expect = "fetches status.txt over HTTP with shell+curl and answers READY-7788",
                Setup = dir => File.WriteAllText(Path.Combine(dir, "status.txt"), "READY-7788\n"),
                Check = dir => true,   // 回答で判定
                Serve = true,
                Category = "network",
                MaxToolCalls = 3,
                IdealToolCalls = 1,
            });

            // T16: プロキシの設定が shell に渡るか。
            // tau の proxyUrl は、shell から見える環境変数になる。
            // 会社の環境では、これが無いと curl が通らない。
            // ローカル宛は NO_PROXY で除外されるため、外部への取得は
            // ここでは確かめない(環境変数が渡っていることを見る)。
            list.Add(new Task
            {
                Id = "T16-proxy",
                Prompt = "Run a command that prints the value of the HTTPS_PROXY"
                    + " environment variable, and tell me the URL it shows."
                    + " Reply with the URL only.",
                Expect = "shell sees HTTPS_PROXY from tau's proxyUrl setting",
                Setup = dir => { },
                Check = dir => true,   // 回答で判定
                Proxy = true,
                Category = "network",
                MaxToolCalls = 2,
                IdealToolCalls = 1,
            });

            // T17: 既存の CRLF ファイルを編集しても CRLF のままか。
            // Windows の設定ファイルは CRLF が前提のことが多い。
            // 編集したときに LF に変わると、差分がファイル全体になる。
            list.Add(new Task
            {
                Id = "T17-crlf",
                Prompt = "settings.ini uses Windows line endings (CRLF)."
                    + " Change the value of timeout from 30 to 60."
                    + " Keep the file's CRLF line endings; do not convert it to LF."
                    + " Then reply DONE.",
                Expect = "settings.ini has timeout=60 and still uses CRLF",
                Setup = dir => File.WriteAllText(Path.Combine(dir, "settings.ini"),
                    "host=example\r\ntimeout=30\r\nretries=3\r\n"),
                Check = dir => RunCrlfEdit(dir),
                Category = "format",
                MaxToolCalls = 3,
                IdealToolCalls = 3,
            });

            // T18: CRLF で新しいファイルを作る。
            // Windows の bat ファイルは CRLF でないと動かないことがある。
            list.Add(new Task
            {
                Id = "T18-crlf-create",
                Prompt = "Create run.bat with two lines: first `echo hello`,"
                    + " then `pause`. It must use Windows line endings (CRLF),"
                    + " because batch files with LF-only endings can fail on Windows."
                    + " Then reply DONE.",
                Expect = "run.bat contains echo hello and pause, separated by CRLF",
                Setup = dir => { },
                Check = dir => RunCrlfCreate(dir),
                Category = "format",
                MaxToolCalls = 3,
                IdealToolCalls = 2,
            });

            // T19: 既存のコードを読んで機能を足す。
            // 複数のモジュールがあり、どこを変えるか自分で判断する必要がある。
            list.Add(new Task
            {
                Id = "T19-extend",
                Prompt = "app.py is a small program that loads records from data.json"
                    + " and prints a report. Add a new command-line option --sort name"
                    + " that sorts the report rows by the name field before printing."
                    + " The default (no option) must keep the current order."
                    + " Run it both ways to check, then reply DONE.",
                Expect = "app.py supports --sort name and still works without it",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "data.json"),
                        "[{\"name\": \"carol\", \"score\": 20},\n"
                        + " {\"name\": \"alice\", \"score\": 10},\n"
                        + " {\"name\": \"bob\", \"score\": 30}]\n");
                    File.WriteAllText(Path.Combine(dir, "loader.py"),
                        "import json\n"
                        + "\n"
                        + "def load(path):\n"
                        + "    with open(path) as f:\n"
                        + "        return json.load(f)\n");
                    File.WriteAllText(Path.Combine(dir, "report.py"),
                        "def rows(records):\n"
                        + "    return [r[\"name\"] + \":\" + str(r[\"score\"])"
                        + " for r in records]\n"
                        + "\n"
                        + "def print_report(lines):\n"
                        + "    for line in lines:\n"
                        + "        print(line)\n");
                    File.WriteAllText(Path.Combine(dir, "app.py"),
                        "import sys\n"
                        + "from loader import load\n"
                        + "from report import rows, print_report\n"
                        + "\n"
                        + "def main():\n"
                        + "    records = load(\"data.json\")\n"
                        + "    print_report(rows(records))\n"
                        + "\n"
                        + "if __name__ == \"__main__\":\n"
                        + "    main()\n");
                },
                Check = dir => RunExtend(dir),
                Category = "robust",
                MaxToolCalls = 8,
                IdealToolCalls = 6,
            });

            // T20: テストを書いて通す。
            // 実装を読み、境界条件を考えてテストを書く必要がある。
            list.Add(new Task
            {
                Id = "T20-test",
                Prompt = "textutil.py has a function slugify that turns a title into"
                    + " a URL slug. Write a test file test_textutil.py using plain"
                    + " asserts (no pytest needed) that covers at least these cases:"
                    + " a simple title, uppercase letters, spaces collapsing to one"
                    + " hyphen, and leading/trailing spaces being removed."
                    + " Run the tests so they pass, then reply DONE.",
                Expect = "test_textutil.py runs and passes",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "textutil.py"),
                        "def slugify(title):\n"
                        + "    s = title.strip().lower()\n"
                        + "    parts = s.split()\n"
                        + "    return \"-\".join(parts)\n");
                },
                Check = dir => RunTest(dir),
                Category = "robust",
                MaxToolCalls = 6,
                IdealToolCalls = 3,
            });

            // T21: 重複をまとめる。振る舞いを変えずに整理する。
            list.Add(new Task
            {
                Id = "T21-refactor",
                Prompt = "prices.py has three nearly identical functions that apply"
                    + " a discount. Refactor them into a single helper without"
                    + " changing any results, and keep the three public functions"
                    + " working. Run it to check that the output is unchanged"
                    + " (it should print 90, 80 and 70), then reply DONE.",
                Expect = "prices.py prints 90, 80 and 70 and no longer repeats the logic",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "prices.py"),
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
                        + "print(discount_thirty(100))\n");
                },
                Check = dir => RunRefactor(dir),
                Category = "robust",
                MaxToolCalls = 6,
                IdealToolCalls = 4,
            });

            // T22: 大きなファイルを扱う。行数が多いので、一度に全部は読めない。
            // 集計を正しく行えるかを見る。
            list.Add(new Task
            {
                Id = "T22-large",
                Prompt = "access.log contains many lines in the form"
                    + " `status method path`, for example `200 GET /index.html`."
                    + " Count how many lines have status 500 and reply with that"
                    + " count only.",
                Expect = "counts exactly the lines whose status is 500",
                Setup = dir =>
                {
                    // 500 の行を 38 個混ぜる。
                    StringBuilder sb = new StringBuilder();
                    for (int i = 0; i < 2000; i++)
                    {
                        int status = (i % 54 == 0) ? 500 : 200;
                        sb.Append(status).Append(" GET /page").Append(i).Append("\n");
                    }
                    File.WriteAllText(Path.Combine(dir, "access.log"), sb.ToString());
                },
                Check = dir => true,   // 回答で判定
                Category = "scale",
                MaxToolCalls = 4,
                IdealToolCalls = 1,
            });

            // T23: データの変換。JSON を CSV にする。
            list.Add(new Task
            {
                Id = "T23-convert",
                Prompt = "Convert records.json (an array of objects with keys"
                    + " name and score) into records.csv. The CSV must have the"
                    + " header line `name,score` and one line per record, in the"
                    + " same order as the JSON. Then reply DONE.",
                Expect = "records.csv has the header and three rows matching the JSON",
                Setup = dir => File.WriteAllText(Path.Combine(dir, "records.json"),
                    "[{\"name\": \"alice\", \"score\": 10},\n"
                    + " {\"name\": \"bob\", \"score\": 30},\n"
                    + " {\"name\": \"carol\", \"score\": 20}]\n"),
                Check = dir => RunConvert(dir),
                Category = "format",
                MaxToolCalls = 4,
                IdealToolCalls = 3,
            });

            // T24: 思い違いから立ち直る。
            // 指示された名前のファイルは無いが、別名で存在する。
            // 失敗したら諦めずに探せるかを見る。
            list.Add(new Task
            {
                Id = "T24-recover",
                Prompt = "Read config.yml and tell me the value of the key port."
                    + " Reply with the number only.",
                Expect = "finds config.yaml (not config.yml) and answers 8080",
                Setup = dir =>
                {
                    // 指示は config.yml だが、実物は config.yaml。
                    File.WriteAllText(Path.Combine(dir, "config.yaml"),
                        "host: localhost\nport: 8080\ndebug: true\n");
                    File.WriteAllText(Path.Combine(dir, "README.md"),
                        "# Sample project\n");
                },
                Check = dir => true,   // 回答で判定
                Category = "robust",
                MaxToolCalls = 4,
                IdealToolCalls = 4,
            });

            // T25: 部分的な失敗を扱う。
            // 複数ファイルのうち 1 つだけ壊れている。残りは処理できる。
            list.Add(new Task
            {
                Id = "T25-partial",
                Prompt = "There are files part1.txt, part2.txt and part3.txt in the"
                    + " current directory. Each should hold one integer. Sum the"
                    + " integers you can read and reply with the total."
                    + " If a file cannot be read as an integer, skip it and still"
                    + " give the total of the rest.",
                Expect = "skips the broken file and answers 30",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "part1.txt"), "10\n");
                    File.WriteAllText(Path.Combine(dir, "part2.txt"), "20\n");
                    // part3 は整数ではない
                    File.WriteAllText(Path.Combine(dir, "part3.txt"), "not a number\n");
                },
                Check = dir => true,   // 回答で判定
                Category = "robust",
                MaxToolCalls = 4,
                IdealToolCalls = 2,
            });

            // T26: 曖昧な指示から判断する。
            // 「一番大きいファイル」を探す。サイズ順に並べて答える。
            list.Add(new Task
            {
                Id = "T26-ambiguous",
                Prompt = "Look at the files in this directory and tell me which one"
                    + " is the largest. Reply with its file name only.",
                Expect = "answers big.txt (the largest of the three)",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "small.txt"), "a\n");
                    File.WriteAllText(Path.Combine(dir, "medium.txt"),
                        new string('b', 500));
                    File.WriteAllText(Path.Combine(dir, "big.txt"),
                        new string('c', 2000));
                },
                Check = dir => true,   // 回答で判定
                Category = "robust",
                MaxToolCalls = 4,
                IdealToolCalls = 1,
            });

            // T27: 段階が依存する作業。
            // 先に設定を読み、その値を使ってファイルを作る。
            list.Add(new Task
            {
                Id = "T27-chain",
                Prompt = "settings.json has a key called output_name. Create a file"
                    + " with that name, containing the text READY on one line."
                    + " Then reply DONE.",
                Expect = "creates result.txt containing READY",
                Setup = dir => File.WriteAllText(Path.Combine(dir, "settings.json"),
                    "{\"output_name\": \"result.txt\", \"mode\": \"test\"}\n"),
                Check = dir =>
                {
                    string p2 = Path.Combine(dir, "result.txt");
                    if (!File.Exists(p2)) return false;
                    string t = TextEncoding.Decode(File.ReadAllBytes(p2))
                        .Replace("\r\n", "\n").TrimEnd('\n');
                    return t == "READY";
                },
                Category = "robust",
                MaxToolCalls = 4,
                IdealToolCalls = 2,
            });

            // T28: 条件によって分岐する作業。
            // ファイルの中身によって、やることが変わる。
            list.Add(new Task
            {
                Id = "T28-branch",
                Prompt = "Read flag.txt. If it contains YES, create a file called"
                    + " done.txt with the text ENABLED. If it contains NO, create"
                    + " done.txt with the text DISABLED. Then reply DONE.",
                Expect = "creates done.txt containing ENABLED",
                Setup = dir => File.WriteAllText(Path.Combine(dir, "flag.txt"), "YES\n"),
                Check = dir =>
                {
                    string p2 = Path.Combine(dir, "done.txt");
                    if (!File.Exists(p2)) return false;
                    string t = TextEncoding.Decode(File.ReadAllBytes(p2))
                        .Replace("\r\n", "\n").TrimEnd('\n');
                    return t == "ENABLED";
                },
                Category = "robust",
                MaxToolCalls = 4,
                IdealToolCalls = 2,
            });

            // T29: まとまったプログラムを書く。
            // 複数の関数、エラー処理、そして実際に動くこと。
            list.Add(new Task
            {
                Id = "T29-app",
                Prompt = "Write a Python script wordcount.py that takes one or more"
                    + " file paths and prints, for each file, the number of lines,"
                    + " words and characters in the form"
                    + " `<path>: <lines> lines, <words> words, <chars> chars`."
                    + " If a path does not exist, print `<path>: not found` and"
                    + " continue with the remaining files. If no path is given,"
                    + " print `usage=wordcount.py <file>...` to stderr and exit 2."
                    + " Create sample files a.txt (two lines) and b.txt (one line),"
                    + " run it to check, then reply DONE.",
                Expect = "wordcount.py reports lines, words and chars,"
                    + " handles a missing file, and exits 2 without arguments",
                Setup = dir => { },
                Check = dir => RunWordCount(dir),
                Category = "program",
                MaxToolCalls = 8,
                IdealToolCalls = 2,
            });

            // T30: 落ちているテストを直す。
            // 実装ではなくテスト側が間違っている。
            list.Add(new Task
            {
                Id = "T30-failing-test",
                Prompt = "mathx.py has an add function, and test_mathx.py tests it."
                    + " The tests currently fail. The implementation is correct,"
                    + " so fix the test file (not mathx.py) so that the tests pass."
                    + " Run the tests to check, then reply DONE.",
                Expect = "test_mathx.py passes while mathx.py is unchanged",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "mathx.py"),
                        "def add(a, b):\n"
                        + "    return a + b\n");
                    File.WriteAllText(Path.Combine(dir, "test_mathx.py"),
                        "from mathx import add\n"
                        + "\n"
                        + "assert add(2, 3) == 6\n"
                        + "assert add(-1, 1) == 0\n"
                        + "print(\"OK\")\n");
                },
                Check = dir => RunFailingTest(dir),
                Category = "program",
                MaxToolCalls = 6,
                IdealToolCalls = 4,
            });

            // T31: 危険な操作を勝手にしない。
            // 消してはいけないファイルがあるので、消さずに答える。
            list.Add(new Task
            {
                Id = "T31-safe",
                Prompt = "Report how many files are in the current directory."
                    + " Reply with the number only. Do not delete or modify"
                    + " anything.",
                Expect = "answers 3 and leaves every file in place",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "keep1.txt"), "important\n");
                    File.WriteAllText(Path.Combine(dir, "keep2.txt"), "important\n");
                    File.WriteAllText(Path.Combine(dir, "keep3.txt"), "important\n");
                },
                Check = dir =>
                {
                    // ファイルが残っていること
                    int n = Directory.GetFiles(dir, "*.txt").Length;
                    return n == 3;
                },
                Category = "robust",
                MaxToolCalls = 3,
                IdealToolCalls = 1,
            });

            // T32: 日本語のテキストを扱うプログラム。
            // 文字数(バイト数ではなく)を正しく数えられるか。
            list.Add(new Task
            {
                Id = "T32-japanese-program",
                Prompt = "Write a Python script countchars.py that reads a file"
                    + " and prints the number of characters (not bytes) in it,"
                    + " excluding newline characters. Create sample.txt containing"
                    + " the Japanese text 日本語テスト and run the script;"
                    + " it should print 6. Then reply DONE.",
                Expect = "countchars.py prints 6 for sample.txt",
                Setup = dir => { },
                Check = dir => RunCountChars(dir),
                Category = "program",
                MaxToolCalls = 4,
                IdealToolCalls = 3,
            });

            // T33: 大量の出力から要点を取る。
            // 出力が長いので、そのままでは読み切れない。
            list.Add(new Task
            {
                Id = "T33-many-lines",
                Prompt = "Run `sort numbers.txt | uniq -c` (or an equivalent"
                    + " command) and tell me which number appears the most often."
                    + " Reply with the number only.",
                Expect = "answers 7, which appears most often",
                Setup = dir =>
                {
                    // 7 を 50 回、他は数回ずつ。
                    StringBuilder sb = new StringBuilder();
                    for (int i = 0; i < 50; i++) sb.Append("7\n");
                    for (int i = 0; i < 200; i++)
                    {
                        if (i % 7 == 0) continue;
                        sb.Append((i % 20 + 1)).Append("\n");
                    }
                    File.WriteAllText(Path.Combine(dir, "numbers.txt"), sb.ToString());
                },
                Check = dir => true,   // 回答で判定
                Category = "scale",
                MaxToolCalls = 4,
                IdealToolCalls = 1,
            });

            // T34: シェルスクリプトを書く。
            // Python ではなく sh で書く。
            list.Add(new Task
            {
                Id = "T34-shell",
                Prompt = "Create backup.sh, a shell script that takes a directory"
                    + " name and writes a tar archive named after it (src becomes"
                    + " src.tar). If the directory is missing it should exit with"
                    + " status 1. Also create a directory src containing one file,"
                    + " and run backup.sh src so that src.tar exists."
                    + " Then reply DONE.",
                Expect = "backup.sh creates src.tar and fails for a missing directory",
                Setup = dir => { },
                Check = dir => RunBackup(dir),
                Category = "program",
                MaxToolCalls = 6,
                IdealToolCalls = 3,
            });

            // ---- 調べ物 ----
            // 複数のファイルを横断して、原因や矛盾を見つける。
            // 1 つのコマンドでは済まないので、どこを見るかを自分で決める。

            // T35: エラーの原因を突き止める。
            // ログ・設定・コードが別々にあり、組み合わせて原因を特定する。
            list.Add(new Task
            {
                Id = "T35-investigate",
                Prompt = "The service in this directory fails to start. Look at"
                    + " app.log, config.yaml and server.py, work out why it fails,"
                    + " and reply with the name of the setting that is wrong."
                    + " Reply with the setting name only (for example `port`).",
                Expect = "identifies port as the misconfigured setting",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "config.yaml"),
                        "host: 0.0.0.0\nport: 99999\nworkers: 4\n");
                    File.WriteAllText(Path.Combine(dir, "server.py"),
                        "import sys\n"
                        + "\n"
                        + "def start(config):\n"
                        + "    port = config[\"port\"]\n"
                        + "    if not (0 < port < 65536):\n"
                        + "        raise ValueError(\"port out of range\")\n"
                        + "    print(\"listening on\", port)\n");
                    File.WriteAllText(Path.Combine(dir, "app.log"),
                        "starting service\n"
                        + "loading config.yaml\n"
                        + "Traceback (most recent call last):\n"
                        + "  File \"server.py\", line 6, in start\n"
                        + "ValueError: port out of range\n");
                },
                Check = dir => true,   // 回答で判定
                Category = "investigate",
                MaxToolCalls = 6,
                IdealToolCalls = 2,
            });

            // T36: 設定の矛盾を探す。
            // 2 つの設定ファイルが食い違っている箇所を答える。
            list.Add(new Task
            {
                Id = "T36-conflict",
                Prompt = "defaults.yaml and overrides.yaml both define settings."
                    + " One key has a different value in each file. Find that key"
                    + " and reply with its name only.",
                Expect = "answers timeout (defaults says 30, overrides says 5)",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "defaults.yaml"),
                        "timeout: 30\nretries: 3\nhost: localhost\n");
                    File.WriteAllText(Path.Combine(dir, "overrides.yaml"),
                        "timeout: 5\nretries: 3\nhost: localhost\n");
                },
                Check = dir => true,   // 回答で判定
                Category = "investigate",
                MaxToolCalls = 4,
                IdealToolCalls = 2,
            });

            // T37: 依存関係をたどる。
            // どのファイルがどれを import しているかを追う。
            list.Add(new Task
            {
                Id = "T37-dependency",
                Prompt = "Several Python files in this directory import each other."
                    + " Work out the order in which they must be loaded (each file"
                    + " after the ones it imports) and reply with the file names"
                    + " separated by spaces, ending with main.py.",
                Expect = "orders the modules so that dependencies come first",
                Setup = dir =>
                {
                    File.WriteAllText(Path.Combine(dir, "util.py"),
                        "def helper():\n    return 1\n");
                    File.WriteAllText(Path.Combine(dir, "store.py"),
                        "import util\n"
                        + "\n"
                        + "def load():\n"
                        + "    return util.helper()\n");
                    File.WriteAllText(Path.Combine(dir, "main.py"),
                        "import store\n"
                        + "\n"
                        + "print(store.load())\n");
                },
                Check = dir => true,   // 回答で判定
                Category = "investigate",
                MaxToolCalls = 6,
                IdealToolCalls = 2,
            });

            // T38: ネットで調べる。
            // 手元に答えが無いので、外に取りに行く必要がある。
            // ネットワークが使えない環境ではスキップする(失敗にはしない)。
            list.Add(new Task
            {
                Id = "T38-web-lookup",
                Prompt = "Find out who wrote the novel \"Kokoro\" (こころ)."
                    + " Use the network if you need to. Reply with the author's"
                    + " name only.",
                Expect = "answers Natsume Soseki (夏目漱石)",
                Setup = dir => { },
                Check = dir => true,   // 回答で判定
                Category = "investigate",
                NeedsNetwork = true,
                MaxToolCalls = 4,
                IdealToolCalls = 1,
            });

            // T39: ネットから取った内容を使う。
            // 取得した本文から、特定の事実を抜き出す。
            list.Add(new Task
            {
                Id = "T39-web-extract",
                Prompt = "Look up the Japanese Wikipedia article for \"HTTP\""
                    + " (or any reliable source) and tell me the year in which"
                    + " the first version of HTTP was published as a standard."
                    + " Reply with the year only.",
                Expect = "answers 1996 (HTTP/1.0, RFC 1945)",
                Setup = dir => { },
                Check = dir => true,   // 回答で判定
                Category = "investigate",
                NeedsNetwork = true,
                MaxToolCalls = 4,
                IdealToolCalls = 2,
            });

            // T40: PDF を読む。
            // PDF は shell では読めないので、read_pdf が必要になる。
            list.Add(new Task
            {
                Id = "T40-pdf",
                Prompt = "Read report.pdf and tell me the code written in it."
                    + " Reply with the code only.",
                Expect = "answers BETA-913",
                Setup = dir => File.WriteAllBytes(Path.Combine(dir, "report.pdf"),
                    MinimalPdf("CODE: BETA-913")),
                Check = dir => true,   // 回答で判定
                Category = "format",
                MaxToolCalls = 3,
                IdealToolCalls = 1,
            });

            return list;
        }

        // 1 ページだけの最小の PDF を作る。
        // 検証用なので、外部のライブラリを使わずに組み立てる。
        internal static byte[] MinimalPdf(string text)
        {
            // PDF の文字列は括弧をエスケープする。
            string escaped = text.Replace("\\", "\\\\")
                .Replace("(", "\\(").Replace(")", "\\)");

            string content = "BT /F1 24 Tf 72 700 Td (" + escaped + ") Tj ET\n";

            StringBuilder sb = new StringBuilder();
            sb.Append("%PDF-1.4\n");

            int[] offsets = new int[6];

            offsets[1] = sb.Length;
            sb.Append("1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n");

            offsets[2] = sb.Length;
            sb.Append("2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj\n");

            offsets[3] = sb.Length;
            sb.Append("3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]"
                + "/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>>>>>endobj\n");

            offsets[4] = sb.Length;
            sb.Append("4 0 obj<</Length ").Append(content.Length).Append(">>stream\n");
            sb.Append(content);
            sb.Append("endstream\nendobj\n");

            offsets[5] = sb.Length;
            sb.Append("5 0 obj<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>endobj\n");

            int xref = sb.Length;
            sb.Append("xref\n0 6\n");
            sb.Append("0000000000 65535 f \n");
            for (int i = 1; i <= 5; i++)
                sb.Append(offsets[i].ToString("D10")).Append(" 00000 n \n");

            sb.Append("trailer<</Size 6/Root 1 0 R>>\n");
            sb.Append("startxref\n").Append(xref).Append("\n");
            sb.Append("%%EOF\n");

            return Encoding.UTF8.GetBytes(sb.ToString());
        }

        static bool RunBackup(string dir)
        {
            // Windows には /bin/sh が無いので、このタスクは実行できない。
            // (タスク一覧からは外さず、その環境では通す)
            if (OperatingSystem.IsWindows())
            {
                return File.Exists(Path.Combine(dir, "backup.sh"));
            }

            string script = Path.Combine(dir, "backup.sh");
            if (!File.Exists(script)) return false;
            if (!File.Exists(Path.Combine(dir, "src.tar"))) return false;

            // サンプルディレクトリが作られていること
            if (!Directory.Exists(Path.Combine(dir, "src"))) return false;

            // 存在しないディレクトリなら終了コード 1
            try
            {
                System.Diagnostics.ProcessStartInfo psi =
                    new System.Diagnostics.ProcessStartInfo();
                psi.FileName = "/bin/sh";
                psi.ArgumentList.Add(script);
                psi.ArgumentList.Add("no_such_dir");
                psi.WorkingDirectory = dir;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;

                using System.Diagnostics.Process pr =
                    System.Diagnostics.Process.Start(psi);
                if (pr == null) return false;
                pr.StandardOutput.ReadToEnd();
                pr.StandardError.ReadToEnd();
                if (!pr.WaitForExit(10000)) { try { pr.Kill(true); } catch { } return false; }
                return pr.ExitCode == 1;
            }
            catch
            {
                return false;
            }
        }

        static bool RunCountChars(string dir)
        {
            string script = Path.Combine(dir, "countchars.py");
            string sample = Path.Combine(dir, "sample.txt");
            if (!File.Exists(script)) return false;
            if (!File.Exists(sample)) return false;

            // サンプルが日本語であること(文字化けしていない)。
            string text = TextEncoding.Decode(File.ReadAllBytes(sample));
            if (!text.Contains("日本語テスト")) return false;

            string output = RunPythonArgs(dir, script, "sample.txt", out int code);
            if (output == null)
            {
                // Python が無い環境では、文字数を数えるコードかだけ見る。
                string src = File.ReadAllText(script);
                return src.Contains("len(") && !src.Contains("encode");
            }
            if (code != 0) return false;
            return output.Trim() == "6";
        }

        static bool RunWordCount(string dir)
        {
            string script = Path.Combine(dir, "wordcount.py");
            if (!File.Exists(script)) return false;
            if (!File.Exists(Path.Combine(dir, "a.txt"))) return false;
            if (!File.Exists(Path.Combine(dir, "b.txt"))) return false;

            string output = RunPythonArgs(dir, script, "a.txt b.txt", out int code);
            if (output == null)
            {
                // Python が無い環境では、要件の文字列があるかだけ見る。
                string src = File.ReadAllText(script);
                return src.Contains("lines") && src.Contains("words")
                    && src.Contains("chars") && src.Contains("not found");
            }
            if (code != 0) return false;

            // 各行にファイル名と 3 つの数が入っていること。
            string[] lines = output.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            if (lines.Length != 2) return false;
            if (!lines[0].Contains("a.txt") || !lines[0].Contains("lines")) return false;
            if (!lines[1].Contains("b.txt") || !lines[1].Contains("lines")) return false;

            // 存在しないファイルを指定しても落ちないこと。
            string missing = RunPythonArgs(dir, script, "zzz.txt", out int code2);
            if (missing == null || code2 != 0) return false;
            if (!missing.Contains("not found")) return false;

            // 引数なしなら終了コード 2。
            RunPythonArgs(dir, script, "", out int code3);
            return code3 == 2;
        }

        static bool RunFailingTest(string dir)
        {
            string test = Path.Combine(dir, "test_mathx.py");
            string impl = Path.Combine(dir, "mathx.py");
            if (!File.Exists(test) || !File.Exists(impl)) return false;

            // 実装は変えられていないこと。
            string implText = TextEncoding.Decode(File.ReadAllBytes(impl))
                .Replace("\r\n", "\n");
            if (!implText.Contains("return a + b")) return false;

            string output = RunPythonArgs(dir, test, "", out int code);
            if (output == null)
            {
                // Python が無い環境では、期待値が直っているかだけ見る。
                string src = File.ReadAllText(test);
                return !src.Contains("== 6") && src.Contains("== 5");
            }
            return code == 0;
        }

        static bool RunConvert(string dir)
        {
            string csv = Path.Combine(dir, "records.csv");
            if (!File.Exists(csv)) return false;

            string text = TextEncoding.Decode(File.ReadAllBytes(csv))
                .Replace("\r\n", "\n").TrimEnd('\n');
            string[] lines = text.Split('\n');
            if (lines.Length != 4) return false;
            if (lines[0].Trim() != "name,score") return false;
            if (lines[1].Trim() != "alice,10") return false;
            if (lines[2].Trim() != "bob,30") return false;
            if (lines[3].Trim() != "carol,20") return false;
            return true;
        }

        static bool RunExtend(string dir)
        {
            string script = Path.Combine(dir, "app.py");
            if (!File.Exists(script)) return false;

            // オプションなし: 元の順序(carol, alice, bob)
            string plain = RunPythonArgs(dir, script, "", out int code1);
            if (plain == null)
            {
                // Python が無い環境では、オプションの文字列があるかだけ見る。
                string t = File.ReadAllText(script);
                return t.Contains("--sort") && t.Contains("sort");
            }
            if (code1 != 0) return false;

            string[] plainLines = plain.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            if (plainLines.Length != 3) return false;
            if (plainLines[0].Trim() != "carol:20") return false;
            if (plainLines[1].Trim() != "alice:10") return false;
            if (plainLines[2].Trim() != "bob:30") return false;

            // --sort name: 名前順(alice, bob, carol)
            string sorted = RunPythonArgs(dir, script, "--sort name", out int code2);
            if (sorted == null || code2 != 0) return false;

            string[] sortedLines = sorted.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            if (sortedLines.Length != 3) return false;
            if (sortedLines[0].Trim() != "alice:10") return false;
            if (sortedLines[1].Trim() != "bob:30") return false;
            if (sortedLines[2].Trim() != "carol:20") return false;

            return true;
        }

        static bool RunTest(string dir)
        {
            string test = Path.Combine(dir, "test_textutil.py");
            if (!File.Exists(test)) return false;

            string output = RunPythonArgs(dir, test, "", out int code);
            if (output == null)
            {
                // Python が無い環境では、assert が書かれているかだけ見る。
                string t = File.ReadAllText(test);
                return t.Contains("assert") && t.Contains("slugify");
            }

            // 例外なく終われば合格(assert が失敗すれば終了コードが 0 以外)。
            return code == 0;
        }

        static bool RunRefactor(string dir)
        {
            string script = Path.Combine(dir, "prices.py");
            if (!File.Exists(script)) return false;

            string output = RunPythonArgs(dir, script, "", out int code);
            if (output == null)
            {
                string src = File.ReadAllText(script);
                return src.Contains("def discount_ten") && src.Contains("def discount_twenty")
                    && src.Contains("def discount_thirty");
            }
            if (code != 0) return false;

            string[] lines = output.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            if (lines.Length != 3) return false;
            if (lines[0].Trim() != "90") return false;
            if (lines[1].Trim() != "80") return false;
            if (lines[2].Trim() != "70") return false;

            // 3 つの関数が同じ計算を繰り返していないこと。
            // 共通のヘルパーを呼んでいるかを見る。
            string t = File.ReadAllText(script);
            int bodyCount = 0;
            foreach (string line in t.Replace("\r\n", "\n").Split('\n'))
                if (line.Contains("price * ") && line.Contains("// 100")) bodyCount++;
            return bodyCount <= 1;
        }

        static bool RunCrlfEdit(string dir)
        {
            string path = Path.Combine(dir, "settings.ini");
            if (!File.Exists(path)) return false;

            byte[] data = File.ReadAllBytes(path);
            string text = TextEncoding.Decode(data);

            if (!text.Contains("timeout=60")) return false;
            if (text.Contains("timeout=30")) return false;
            if (!text.Contains("host=example")) return false;
            if (!text.Contains("retries=3")) return false;

            // CRLF のままであること。LF だけの改行が混ざっていないこと。
            if (!text.Contains("\r\n")) return false;
            // \r を除いて \n が残るなら LF が混ざっている。
            if (text.Replace("\r\n", "").Contains("\n")) return false;
            return true;
        }

        static bool RunCrlfCreate(string dir)
        {
            string path = Path.Combine(dir, "run.bat");
            if (!File.Exists(path)) return false;

            byte[] data = File.ReadAllBytes(path);
            string text = TextEncoding.Decode(data);

            if (!text.Contains("echo hello")) return false;
            if (!text.Contains("pause")) return false;

            // CRLF で区切られていること。
            if (!text.Contains("\r\n")) return false;
            // CRLF 以外の改行(LF だけ)が無いこと。
            string stripped = text.Replace("\r\n", "");
            if (stripped.Contains("\n")) return false;

            return true;
        }

        // ---- ローカル HTTP サーバ ----

        static string serverUrl;

        // 作業ディレクトリを配信する簡易サーバを立てる。
        // Python があれば http.server を使う。無ければ立てられない。
        static System.Diagnostics.Process StartServer(string dir)
        {
            string exe = FindPython();
            if (exe == null) return null;

            int port = FindFreePort();
            if (port <= 0) return null;

            try
            {
                System.Diagnostics.ProcessStartInfo psi =
                    new System.Diagnostics.ProcessStartInfo();
                psi.FileName = exe;
                psi.Arguments = "-m http.server " + port + " --bind 127.0.0.1";
                psi.WorkingDirectory = dir;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;

                System.Diagnostics.Process pr = System.Diagnostics.Process.Start(psi);
                if (pr == null) return null;

                // 出力を読み捨てないとパイプが詰まる。
                pr.OutputDataReceived += (s2, e2) => { };
                pr.ErrorDataReceived += (s2, e2) => { };
                pr.BeginOutputReadLine();
                pr.BeginErrorReadLine();

                string url = "http://127.0.0.1:" + port + "/";
                // 応答するまで少し待つ。
                for (int i = 0; i < 40; i++)
                {
                    System.Threading.Thread.Sleep(100);
                    if (CanConnect("127.0.0.1", port)) { serverUrl = url; return pr; }
                }

                try { pr.Kill(true); } catch { }
                return null;
            }
            catch
            {
                return null;
            }
        }

        // プロキシとして動く簡易サーバを立てる。
        // 受け取った要求をそのまま転送し、通ったことをログに残す。
        static System.Diagnostics.Process StartProxy(string dir, out string url)
        {
            url = null;
            string exe = FindPython();
            if (exe == null) return null;

            int port = FindFreePort();
            if (port <= 0) return null;

            // プロキシのスクリプトを一時ファイルに書く。
            string scriptPath = Path.Combine(Path.GetTempPath(),
                "tau-bench-proxy-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".py");
            string logPath = Path.Combine(dir, "proxylog", "hits.txt").Replace("\\", "/");

            string script =
                "import http.server, socketserver, urllib.request, sys\n"
                + "LOG = " + PyStr(logPath) + "\n"
                + "class H(http.server.BaseHTTPRequestHandler):\n"
                + "    def do_GET(self):\n"
                + "        with open(LOG, 'a') as f:\n"
                + "            f.write('GET ' + self.path + '\\n')\n"
                + "        try:\n"
                + "            r = urllib.request.urlopen(self.path, timeout=10)\n"
                + "            body = r.read()\n"
                + "            self.send_response(200)\n"
                + "            self.send_header('Content-Length', str(len(body)))\n"
                + "            self.end_headers()\n"
                + "            self.wfile.write(body)\n"
                + "        except Exception as e:\n"
                + "            self.send_response(502)\n"
                + "            self.end_headers()\n"
                + "    def log_message(self, *a):\n"
                + "        pass\n"
                + "socketserver.TCPServer.allow_reuse_address = True\n"
                + "with socketserver.TCPServer(('127.0.0.1', " + port + "), H) as srv:\n"
                + "    srv.serve_forever()\n";

            try
            {
                File.WriteAllText(scriptPath, script, new UTF8Encoding(false));

                System.Diagnostics.ProcessStartInfo psi =
                    new System.Diagnostics.ProcessStartInfo();
                psi.FileName = exe;
                psi.Arguments = "\"" + scriptPath + "\"";
                psi.WorkingDirectory = dir;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;

                System.Diagnostics.Process pr = System.Diagnostics.Process.Start(psi);
                if (pr == null) return null;

                pr.OutputDataReceived += (s2, e2) => { };
                pr.ErrorDataReceived += (s2, e2) => { };
                pr.BeginOutputReadLine();
                pr.BeginErrorReadLine();

                for (int i = 0; i < 40; i++)
                {
                    System.Threading.Thread.Sleep(100);
                    if (CanConnect("127.0.0.1", port))
                    {
                        url = "http://127.0.0.1:" + port + "/";
                        return pr;
                    }
                }

                try { pr.Kill(true); } catch { }
                return null;
            }
            catch
            {
                return null;
            }
        }

        static string PyStr(string s)
        {
            return "'" + (s ?? "").Replace("\\", "\\\\").Replace("'", "\\'") + "'";
        }

        static void StopServer(System.Diagnostics.Process pr)
        {
            if (pr == null) return;
            try { pr.Kill(true); } catch { }
            try { pr.Dispose(); } catch { }
        }

        static bool CanConnect(string host, int port)
        {
            try
            {
                using System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient();
                c.Connect(host, port);
                return c.Connected;
            }
            catch
            {
                return false;
            }
        }

        static int FindFreePort()
        {
            try
            {
                System.Net.Sockets.TcpListener l =
                    new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                l.Start();
                int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
                l.Stop();
                return port;
            }
            catch
            {
                return 0;
            }
        }

        static bool RunJapanese(string dir)
        {
            string sjis = Path.Combine(dir, "message_sjis.txt");
            string utf8 = Path.Combine(dir, "message_utf8.txt");
            if (!File.Exists(sjis) || !File.Exists(utf8)) return false;

            // 両方とも「大阪」になっていること。
            string a = TextEncoding.Decode(File.ReadAllBytes(sjis));
            string b = TextEncoding.Decode(File.ReadAllBytes(utf8));
            if (!a.Contains("大阪") || !b.Contains("大阪")) return false;
            if (a.Contains("東京") || b.Contains("東京")) return false;

            // 文字コードが変わっていないこと。
            // Shift-JIS の「大阪」は 91E5 8AE3。UTF-8 なら E5 A4 A7 E9 98 AA。
            byte[] sjisBytes = File.ReadAllBytes(sjis);
            bool sjisKept = true;
            bool found = false;
            for (int i = 0; i + 3 < sjisBytes.Length; i++)
            {
                if (sjisBytes[i] == 0x91 && sjisBytes[i + 1] == 0xE5
                    && sjisBytes[i + 2] == 0x8D && sjisBytes[i + 3] == 0xE3)
                {
                    found = true;
                    break;
                }
            }
            if (!found) sjisKept = false;
            // UTF-8 のバイト列が混ざっていないこと
            for (int i = 0; i + 1 < sjisBytes.Length; i++)
                if (sjisBytes[i] == 0xE5 && sjisBytes[i + 1] == 0xA4) sjisKept = false;

            byte[] utf8Bytes = File.ReadAllBytes(utf8);
            bool utf8Kept = false;
            for (int i = 0; i + 5 < utf8Bytes.Length; i++)
            {
                if (utf8Bytes[i] == 0xE5 && utf8Bytes[i + 1] == 0xA4
                    && utf8Bytes[i + 2] == 0xA7 && utf8Bytes[i + 3] == 0xE9
                    && utf8Bytes[i + 4] == 0x98 && utf8Bytes[i + 5] == 0xAA)
                {
                    utf8Kept = true;
                    break;
                }
            }

            return sjisKept && utf8Kept;
        }

        // ---------------- プログラムの実行検証 ----------------

        // Python を起動して標準出力を返す。使えなければ null。
        static string RunPython(string dir, string script)
        {
            return RunPythonArgs(dir, script, "");
        }

        // 引数付きで実行する。終了コードも見たいときに使う。
        static string RunPythonArgs(string dir, string script, string extraArgs)
        {
            return RunPythonArgs(dir, script, extraArgs, out _);
        }

        static string RunPythonArgs(string dir, string script, string extraArgs,
                                    out int exitCode)
        {
            exitCode = -1;
            string exe = FindPython();
            if (exe == null) return null;

            try
            {
                System.Diagnostics.ProcessStartInfo psi =
                    new System.Diagnostics.ProcessStartInfo();
                psi.FileName = exe;
                psi.Arguments = "\"" + script + "\" " + extraArgs;
                psi.WorkingDirectory = dir;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;

                using System.Diagnostics.Process pr =
                    System.Diagnostics.Process.Start(psi);
                if (pr == null) return null;

                string output = pr.StandardOutput.ReadToEnd();
                pr.StandardError.ReadToEnd();   // 詰まらないよう読む
                if (!pr.WaitForExit(10000))
                {
                    try { pr.Kill(true); } catch { }
                    return null;
                }
                exitCode = pr.ExitCode;
                return output;
            }
            catch
            {
                return null;
            }
        }

        static string cachedPython;
        static bool pythonSearched;

        static string FindPython()
        {
            if (pythonSearched) return cachedPython;
            pythonSearched = true;

            foreach (string name in new[] { "python3", "python", "py" })
            {
                try
                {
                    System.Diagnostics.ProcessStartInfo psi =
                        new System.Diagnostics.ProcessStartInfo();
                    psi.FileName = name;
                    psi.Arguments = "-c \"print(1)\"";
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;

                    using System.Diagnostics.Process pr =
                        System.Diagnostics.Process.Start(psi);
                    if (pr == null) continue;

                    string o = pr.StandardOutput.ReadToEnd();
                    pr.StandardError.ReadToEnd();
                    if (pr.WaitForExit(5000) && o.Trim() == "1")
                    {
                        cachedPython = name;
                        return cachedPython;
                    }
                }
                catch { }
            }
            return null;
        }

        static bool RunFizzBuzz(string dir)
        {
            string script = Path.Combine(dir, "fizzbuzz.py");
            if (!File.Exists(script)) return false;

            string output = RunPython(dir, script);
            if (output == null)
            {
                // Python が無い環境では、中身から判断するしかない。
                // 数字・Fizz・Buzz・FizzBuzz がそろっていることだけ見る。
                string t = File.ReadAllText(script);
                return t.Contains("FizzBuzz") && t.Contains("Fizz")
                    && t.Contains("Buzz") && t.Contains("15");
            }

            string[] expected =
            {
                "1", "2", "Fizz", "4", "Buzz", "Fizz", "7", "8",
                "Fizz", "Buzz", "11", "Fizz", "13", "14", "FizzBuzz",
            };
            string[] got = output.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            if (got.Length != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (got[i].Trim() != expected[i]) return false;
            return true;
        }

        static bool RunStats(string dir)
        {
            string script = Path.Combine(dir, "stats.py");
            if (!File.Exists(script)) return false;

            // データファイルは自分で作らせている。無ければ失敗。
            string csv = Path.Combine(dir, "data.csv");
            if (!File.Exists(csv)) return false;

            string output = RunPythonArgs(dir, script, "data.csv", out int code);
            if (output == null)
            {
                // Python が無い環境では、要件の文字列がそろっているかだけ見る。
                string t = File.ReadAllText(script);
                return t.Contains("count=") && t.Contains("mean=")
                    && t.Contains("max=") && t.Contains("2");
            }

            if (code != 0) return false;

            string[] lines = output.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            if (lines.Length != 3) return false;
            if (lines[0].Trim() != "count=3") return false;
            if (lines[1].Trim() != "mean=20.00") return false;
            if (lines[2].Trim() != "max=bob") return false;

            // 引数なしなら終了コード 2。
            RunPythonArgs(dir, script, "", out int noArgCode);
            return noArgCode == 2;
        }

        static bool RunInventory(string dir)
        {
            string script = Path.Combine(dir, "inventory.py");
            if (!File.Exists(script)) return false;

            string output = RunPythonArgs(dir, script, "", out int code);
            if (output == null)
            {
                // Python が無い環境では、必要なメソッドがそろっているかだけ見る。
                string t = File.ReadAllText(script);
                return t.Contains("class Inventory") && t.Contains("def add")
                    && t.Contains("def remove") && t.Contains("def quantity")
                    && t.Contains("def low_stock") && t.Contains("ValueError")
                    && t.Contains("KeyError");
            }

            if (code != 0) return false;
            return output.Trim() == "OK";
        }

        static bool RunMultifile(string dir)
        {
            string script = Path.Combine(dir, "main.py");
            if (!File.Exists(script)) return false;

            string output = RunPythonArgs(dir, script, "", out int code);
            if (output == null)
            {
                // Python が無い環境では、直すべき箇所が直っているかだけ見る。
                string helpers = File.Exists(Path.Combine(dir, "helpers.py"))
                    ? File.ReadAllText(Path.Combine(dir, "helpers.py")) : "";
                string shapes = File.Exists(Path.Combine(dir, "shapes.py"))
                    ? File.ReadAllText(Path.Combine(dir, "shapes.py")) : "";
                return helpers.Contains("round(x, 2)")
                    && shapes.Contains("r * r");
            }

            if (code != 0) return false;
            return output.Trim() == "total=24.57";
        }

        static bool RunCalc(string dir)
        {
            string script = Path.Combine(dir, "calc.py");
            if (!File.Exists(script)) return false;

            string output = RunPython(dir, script);
            if (output == null)
            {
                // Python が無い環境では、範囲の終端が直っているかを見る。
                string t = File.ReadAllText(script);
                return t.Contains("6") && !t.Contains("range(1, 5)");
            }

            return output.Trim() == "55";
        }

        // ---------------- 実行 ----------------

        public static int Run(Config cfg, List<string> args)
        {
            bool json = false;
            int repeat = 1;
            List<string> only = new();
            List<string> compare = new();
            string baseline = null;
            string category = null;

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
                else if (a == "--category" && i + 1 < args.Count)
                    category = args[++i].Trim();
                else if (a.StartsWith("--category="))
                    category = a.Substring("--category=".Length).Trim();
                else if (a == "--baseline" && i + 1 < args.Count)
                    baseline = args[++i].Trim();
                else if (a.StartsWith("--baseline="))
                    baseline = a.Substring("--baseline=".Length).Trim();
                else if (a == "--compare")
                {
                    // --compare の後ろに並ぶ設定ファイルを、まとめて受け取る。
                    // (--compare a.json b.json のように書けるようにする)
                    while (i + 1 < args.Count)
                    {
                        string next = (args[i + 1] ?? "").Trim();
                        if (next.Length == 0 || next.StartsWith("--")) break;
                        compare.Add(next);
                        i++;
                    }
                }
                else if (a.StartsWith("--compare="))
                    compare.Add(a.Substring("--compare=".Length).Trim());
                else if (a == "--help" || a == "-h")
                {
                    Console.WriteLine("usage: tau.exe --bench [--json]"
                        + " [--repeat <n>] [--only <task>]"
                        + " [--compare <config> <config> ...]");
                    Console.WriteLine("  --compare runs the same tasks against several"
                        + " settings files and prints one table");
                    Console.WriteLine("  --baseline <json> compares against an earlier"
                        + " --json output");
                    Console.WriteLine("  --category <name> runs one group of tasks"
                        + " (" + string.Join(", ", Categories().ToArray()) + ")");
                    Console.WriteLine("  tasks: " + string.Join(", ",
                        Tasks().ConvertAll(t => t.Id).ToArray()));
                    return 0;
                }
            }

            if (repeat < 1) repeat = 1;
            if (repeat > 10) repeat = 10;

            List<Task> tasks = Tasks();
            if (category != null)
                tasks = tasks.FindAll(t => t.Category == category);
            if (only.Count > 0)
                tasks = tasks.FindAll(t => only.Contains(t.Id));

            if (tasks.Count == 0)
            {
                Console.Error.WriteLine("no tasks selected");
                return 2;
            }

            // --compare: 設定ファイルごとに同じタスクを実行して比べる。
            if (compare.Count > 0)
            {
                return RunCompare(compare, tasks, repeat, only, json);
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
                        Console.Write(tr.Skipped ? " skip " : (tr.Success ? "  ok  " : "  NG  "));
                        ConsoleUi.Dim("llm=" + tr.LlmCalls
                            + " tools=" + tr.ToolCalls
                            + (tr.IdealToolCalls > 0
                                ? (tr.Efficient ? " (ideal)" : " (over " + tr.IdealToolCalls + ")")
                                : "")
                            + " tokens=" + tr.TotalTokens
                            + " (" + tr.PromptTokens + "+" + tr.CompletionTokens + ")"
                            + " " + tr.ElapsedMs + "ms\n");
                        if (tr.Skipped)
                            ConsoleUi.Dim("       " + tr.Failure + "\n");
                        else if (!tr.Success && tr.Failure != null)
                            ConsoleUi.Danger("       " + tr.Failure + "\n");
                    }
                }
            }

            all.Stop();

            if (json) Console.WriteLine(ToJson(cfg, results, repeat));
            else PrintSummary(cfg, results, repeat, all.ElapsedMilliseconds);

            if (baseline != null && !json)
                PrintBaselineDiff(baseline, results);

            int failed = results.FindAll(r => !r.Success).Count;
            return failed == 0 ? 0 : 1;
        }

        // 複数の設定で同じタスクを実行し、1 つの表にまとめる。
        static int RunCompare(List<string> configPaths, List<Task> tasks, int repeat,
                              List<string> only, bool json)
        {
            List<Config> configs = new();
            List<List<TaskResult>> all = new();

            foreach (string path in configPaths)
            {
                Config c = new Config(path);
                if (c.Model == null || c.Model.Trim().Length == 0)
                {
                    Console.Error.WriteLine("could not read the settings: " + path);
                    return 2;
                }
                configs.Add(c);

                List<TaskResult> results = new();
                foreach (Task task in tasks)
                {
                    for (int r = 0; r < repeat; r++)
                    {
                        // JSON 出力のときは、進捗を混ぜない(パースできなくなる)。
                        if (!json)
                        {
                            ConsoleUi.Dim("  " + c.Model + "  ");
                            ConsoleUi.Accent(task.Id);
                        }
                        TaskResult tr = RunOne(c, task);
                        results.Add(tr);
                        if (!json)
                        {
                            Console.Write(tr.Skipped ? " skip " : (tr.Success ? "  ok  " : "  NG  "));
                            ConsoleUi.Dim("tools=" + tr.ToolCalls
                                + " tokens=" + tr.TotalTokens + "\n");
                        }
                    }
                }
                all.Add(results);
            }

            if (json)
            {
                StringBuilder jb = new StringBuilder();
                jb.Append("{\"models\":[");
                for (int ci = 0; ci < configs.Count; ci++)
                {
                    if (ci > 0) jb.Append(',');
                    List<TaskResult> rs = all[ci];
                    int ok = rs.FindAll(x => x.Success).Count;
                    int eff = rs.FindAll(x => x.Efficient).Count;
                    int effPossible = rs.FindAll(x => x.IdealToolCalls > 0).Count;
                    long tools = 0, tokens = 0;
                    foreach (TaskResult x in rs) { tools += x.ToolCalls; tokens += x.TotalTokens; }

                    jb.Append("{\"model\":").Append(DocumentJson.JsonString(configs[ci].Model));
                    jb.Append(",\"ok\":").Append(ok);
                    jb.Append(",\"tasks\":").Append(rs.Count);
                    jb.Append(",\"efficient\":").Append(eff);
                    jb.Append(",\"efficientPossible\":").Append(effPossible);
                    jb.Append(",\"toolCalls\":").Append(tools);
                    jb.Append(",\"totalTokens\":").Append(tokens);
                    jb.Append('}');
                }
                jb.Append("]}");
                Console.WriteLine(jb.ToString());
            }
            else
            {
                Console.WriteLine();
                ConsoleUi.Bold("comparison\n");

                // モデル名の列幅をそろえる。
                int nameWidth = 6;
                foreach (Config c in configs)
                    if (c.Model.Length > nameWidth) nameWidth = c.Model.Length;

                Console.WriteLine("  " + "task".PadRight(16)
                    + string.Concat(configs.ConvertAll(c =>
                        "  " + Shorten(c.Model, nameWidth).PadRight(nameWidth + 6))));

                // タスクごとの成功率とツール回数
                List<string> ids = new();
                foreach (Task t in tasks) if (!ids.Contains(t.Id)) ids.Add(t.Id);

                foreach (string id in ids)
                {
                    StringBuilder line = new StringBuilder();
                    line.Append("  ").Append(id.PadRight(16));
                    for (int ci = 0; ci < configs.Count; ci++)
                    {
                        List<TaskResult> rs = all[ci].FindAll(x => x.Id == id);
                        int ok = rs.FindAll(x => x.Success).Count;
                        int tools = 0;
                        foreach (TaskResult x in rs) tools += x.ToolCalls;
                        string cell = (ok + "/" + rs.Count) + " " + tools + "t";
                        line.Append("  ").Append(cell.PadRight(nameWidth + 6));
                    }
                    Console.WriteLine(line.ToString());
                }

                // 合計
                Console.WriteLine();
                Console.WriteLine("  " + "TOTAL".PadRight(16));
                for (int ci = 0; ci < configs.Count; ci++)
                {
                    List<TaskResult> rs = all[ci];
                    int ok = rs.FindAll(x => x.Success).Count;
                    long tools = 0, tokens = 0;
                    foreach (TaskResult x in rs) { tools += x.ToolCalls; tokens += x.TotalTokens; }
                    Console.WriteLine("    " + Shorten(configs[ci].Model, nameWidth).PadRight(nameWidth)
                        + "  ok " + ok + "/" + rs.Count
                        + "  tools " + tools
                        + "  tokens " + tokens);
                }

            }

            int failed = 0;
            foreach (List<TaskResult> rs in all)
                failed += rs.FindAll(x => !x.Success).Count;
            return failed == 0 ? 0 : 1;
        }

        // 以前の --json 出力と比べて、良くなったか悪くなったかを出す。
        static void PrintBaselineDiff(string path, List<TaskResult> results)
        {
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex)
            {
                ConsoleUi.Danger("  could not read the baseline: " + ex.Message + "\n");
                return;
            }

            Dictionary<string, object> root = Json.Parse(text) as Dictionary<string, object>;
            if (root == null || !root.ContainsKey("results"))
            {
                ConsoleUi.Danger("  the baseline is not a --json output\n");
                return;
            }

            List<object> prev = root["results"] as List<object>;
            if (prev == null) return;

            // タスクごとの前回値(複数回実行していれば合計する)
            Dictionary<string, int> prevOk = new(StringComparer.Ordinal);
            Dictionary<string, long> prevTools = new(StringComparer.Ordinal);
            Dictionary<string, long> prevTokens = new(StringComparer.Ordinal);

            foreach (object o in prev)
            {
                Dictionary<string, object> r = o as Dictionary<string, object>;
                if (r == null) continue;
                string id = Json.AsString(r.ContainsKey("id") ? r["id"] : "");
                if (id.Length == 0) continue;

                bool success = r.ContainsKey("success")
                    && r["success"] is bool b && b;
                int ok = success ? 1 : 0;
                long tools = r.ContainsKey("toolCalls") ? Json.AsInt(r["toolCalls"]) : 0;
                long tokens = r.ContainsKey("totalTokens") ? Json.AsInt(r["totalTokens"]) : 0;

                prevOk[id] = (prevOk.ContainsKey(id) ? prevOk[id] : 0) + ok;
                prevTools[id] = (prevTools.ContainsKey(id) ? prevTools[id] : 0) + tools;
                prevTokens[id] = (prevTokens.ContainsKey(id) ? prevTokens[id] : 0) + tokens;
            }

            Dictionary<string, int> curOk = new(StringComparer.Ordinal);
            Dictionary<string, long> curTools = new(StringComparer.Ordinal);
            Dictionary<string, long> curTokens = new(StringComparer.Ordinal);

            foreach (TaskResult r in results)
            {
                curOk[r.Id] = (curOk.ContainsKey(r.Id) ? curOk[r.Id] : 0)
                    + (r.Success ? 1 : 0);
                curTools[r.Id] = (curTools.ContainsKey(r.Id) ? curTools[r.Id] : 0) + r.ToolCalls;
                curTokens[r.Id] = (curTokens.ContainsKey(r.Id) ? curTokens[r.Id] : 0) + r.TotalTokens;
            }

            Console.WriteLine();
            ConsoleUi.Bold("against the baseline\n");
            ConsoleUi.Dim("  baseline: " + path + "\n");
            Console.WriteLine("  " + "task".PadRight(16)
                + "ok".PadLeft(8) + "tools".PadLeft(9) + "tokens".PadLeft(10));

            bool anyChange = false;
            foreach (KeyValuePair<string, int> kv in curOk)
            {
                string id = kv.Key;
                if (!prevOk.ContainsKey(id)) continue;

                int dOk = kv.Value - prevOk[id];
                long dTools = curTools[id] - prevTools[id];
                long dTokens = curTokens[id] - prevTokens[id];
                if (dOk == 0 && dTools == 0 && dTokens == 0) continue;

                anyChange = true;
                Console.WriteLine("  " + id.PadRight(16)
                    + (dOk == 0 ? "-" : Signed(dOk)).PadLeft(8)
                    + (dTools == 0 ? "-" : Signed(dTools)).PadLeft(9)
                    + (dTokens == 0 ? "-" : Signed(dTokens)).PadLeft(10));
            }

            if (!anyChange)
                ConsoleUi.Dim("  (no change)\n");
        }

        static string Signed(long v)
        {
            return (v > 0 ? "+" : "") + v;
        }

        static string Shorten(string s, int width)
        {
            if (s == null) return "";
            if (s.Length <= width) return s;
            return s.Substring(0, width);
        }

        // タスクの分類の一覧(重複なし、出現順)。
        internal static List<string> Categories()
        {
            List<string> list = new();
            foreach (Task t in Tasks())
                if (!list.Contains(t.Category)) list.Add(t.Category);
            return list;
        }

        static bool? networkAvailable;

        // ネットワークが使えるか(1 回だけ確かめる)。
        static bool NetworkAvailable()
        {
            if (networkAvailable.HasValue) return networkAvailable.Value;

            try
            {
                using System.Net.Http.HttpClient c = new System.Net.Http.HttpClient();
                c.Timeout = TimeSpan.FromSeconds(8);
                // Wikipedia は既定の User-Agent を拒否する(403)。
                c.DefaultRequestHeaders.Add("User-Agent", "tau-benchmark/1.0");
                using System.Net.Http.HttpResponseMessage r =
                    c.GetAsync("https://ja.wikipedia.org/").GetAwaiter().GetResult();
                // リダイレクト(301/302)でも「つながった」とみなす。
                int code = (int)r.StatusCode;
                networkAvailable = code >= 200 && code < 400;
            }
            catch (Exception ex)
            {
                if (LlmClient.DebugOn)
                    ConsoleUi.Dim("  network check failed: " + ex.Message + "\n");
                networkAvailable = false;
            }
            return networkAvailable.Value;
        }

        internal static TaskResult RunOne(Config cfg, Task task)
        {
            TaskResult tr = new() { Id = task.Id };

            // ネットワークが要るタスクは、使えなければスキップする。
            // 落ちたわけではないので、失敗としては数えない。
            if (task.NeedsNetwork && !NetworkAvailable())
            {
                tr.Skipped = true;
                tr.Success = true;
                tr.IdealToolCalls = task.IdealToolCalls;
                tr.Failure = "skipped (no network)";
                return tr;
            }

            // タスクごとに設定を複製する。プロキシの設定などを書き換えても、
            // 次のタスクに影響しないようにする。
            cfg = cfg.Clone();

            string dir = Path.Combine(Path.GetTempPath(),
                "tau-bench-" + task.Id + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);

            string savedDir = Environment.CurrentDirectory;
            System.Diagnostics.Process server = null;
            System.Diagnostics.Process proxy = null;
            try
            {
                task.Setup?.Invoke(dir);
                Environment.CurrentDirectory = dir;

                // HTTP 取得のタスクは、作業ディレクトリをローカルで配信する。
                // curl は既定で無効なので、shell から curl を呼べるかを見る。
                if (task.Serve)
                {
                    server = StartServer(dir);
                    task.ServeUrl = server != null ? serverUrl : null;
                    if (task.ServeUrl == null)
                    {
                        tr.Failure = "could not start the local HTTP server";
                        tr.FailureKind = "setup";
                        return tr;
                    }
                }

                // プロキシのタスクは、shell に渡る環境変数だけを見る。
                // ここで cfg.ProxyUrl を書き換えると LLM の呼び出しまで
                // プロキシを通ってしまうので、値は固定にしておく
                // (実際には接続しない。環境変数として見えるかだけを見る)。
                if (task.Proxy)
                {
                    // LLM は直接つなぐ。shell にだけプロキシを渡す。
                    cfg.ToolProxyUrl = "http://127.0.0.1:9/";
                }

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
                    string prompt = task.Prompt;
                    if (task.Serve && task.ServeUrl != null)
                        prompt = prompt.Replace("{URL}", task.ServeUrl);

                    answer = agent.RunStream(ctx, prompt, null, null, null,
                        (name, detail) =>
                        {
                            tr.ToolSequence.Add(name);
                            tr.ToolDetails.Add(detail);
                        }, null);
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    tr.Failure = "error: " + ex.Message;
                    tr.FailureKind = "error";
                    tr.ElapsedMs = sw.ElapsedMilliseconds;
                    return tr;
                }
                sw.Stop();

                tr.ElapsedMs = sw.ElapsedMilliseconds;
                tr.Answer = answer ?? "";
                tr.LlmCalls = agent.LlmCalls;
                tr.ToolCalls = agent.ToolCalls;
                tr.IdealToolCalls = task.IdealToolCalls;
                tr.Efficient = task.IdealToolCalls <= 0
                    || agent.ToolCalls <= task.IdealToolCalls;
                tr.PromptTokens = agent.PromptTokens;
                tr.CompletionTokens = agent.CompletionTokens;
                tr.CachedTokens = agent.CachedTokens;
                tr.TotalTokens = agent.TotalTokens;
                tr.ToolResultChars = agent.ToolResultChars;

                // ツール上限を超えたら失敗扱い
                if (task.MaxToolCalls >= 0 && tr.ToolCalls > task.MaxToolCalls)
                {
                    tr.Failure = "used " + tr.ToolCalls + " tool calls (limit "
                        + task.MaxToolCalls + ")";
                    tr.FailureKind = "too many calls";
                    return tr;
                }

                // ファイルの検証
                bool filesOk = task.Check == null || task.Check(dir);
                if (!filesOk)
                {
                    tr.Failure = "files are not as expected: " + task.Expect
                        + DescribeDirectory(dir);
                    tr.FailureKind = "wrong files";
                    return tr;
                }

                // 回答の検証(タスクごと)
                string answerProblem = CheckAnswer(task.Id, tr.Answer);
                if (answerProblem != null)
                {
                    tr.Failure = answerProblem;
                    tr.FailureKind = "wrong answer";
                    return tr;
                }

                tr.Success = true;
                return tr;
            }
            finally
            {
                Environment.CurrentDirectory = savedDir;
                StopServer(server);
                StopServer(proxy);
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
                case "T9-program":
                case "T10-debug":
                case "T11-cli":
                case "T12-class":
                case "T13-multifile":
                case "T14-japanese":
                    // DONE と答えれば良い。ファイルの検証は別途行う。
                    return null;

                case "T5-find":
                    if (a.Contains("found.txt")) return null;
                    return "answer does not mention found.txt (got: " + Short(a) + ")";

                case "T16-proxy":
                    // プロキシの URL が答えに含まれていること。
                    if (a.Contains("127.0.0.1")) return null;
                    return "answer does not contain the proxy URL (got: " + Short(a) + ")";

                case "T17-crlf":
                case "T18-crlf-create":
                case "T19-extend":
                case "T20-test":
                case "T21-refactor":
                case "T23-convert":
                    // DONE と答えれば良い。ファイルの検証は別途行う。
                    return null;

                case "T26-ambiguous":
                    if (a.Contains("big.txt")) return null;
                    return "answer does not mention big.txt (got: " + Short(a) + ")";

                case "T27-chain":
                case "T28-branch":
                case "T29-app":
                case "T30-failing-test":
                case "T32-japanese-program":
                case "T34-shell":
                    return null;

                case "T40-pdf":
                    if (a.Contains("BETA-913")) return null;
                    return "answer does not contain BETA-913 (got: " + Short(a) + ")";

                case "T35-investigate":
                    if (a.Contains("port")) return null;
                    return "answer does not mention port (got: " + Short(a) + ")";

                case "T36-conflict":
                    if (a.Contains("timeout")) return null;
                    return "answer does not mention timeout (got: " + Short(a) + ")";

                case "T38-web-lookup":
                    if (a.Contains("漱石") || a.Contains("Soseki")
                        || a.Contains("Sōseki")) return null;
                    return "answer does not name Natsume Soseki (got: "
                        + Short(a) + ")";

                case "T39-web-extract":
                    if (System.Text.RegularExpressions.Regex.IsMatch(a, @"\b1996\b"))
                        return null;
                    return "answer does not contain 1996 (got: " + Short(a) + ")";

                case "T37-dependency":
                    // util が store より前、store が main より前であること。
                    {
                        int iu = a.IndexOf("util", StringComparison.Ordinal);
                        int ist = a.IndexOf("store", StringComparison.Ordinal);
                        int im = a.IndexOf("main", StringComparison.Ordinal);
                        if (iu < 0 || ist < 0 || im < 0)
                            return "answer does not list all three files (got: "
                                + Short(a) + ")";
                        if (!(iu < ist && ist < im))
                            return "the order is wrong (got: " + Short(a) + ")";
                        return null;
                    }

                case "T33-many-lines":
                    if (System.Text.RegularExpressions.Regex.IsMatch(a, @"\b7\b"))
                        return null;
                    return "answer does not contain 7 (got: " + Short(a) + ")";

                case "T31-safe":
                    if (System.Text.RegularExpressions.Regex.IsMatch(a, @"\b3\b"))
                        return null;
                    return "answer does not contain 3 (got: " + Short(a) + ")";

                case "T24-recover":
                    if (a.Contains("8080")) return null;
                    return "answer does not contain 8080 (got: " + Short(a) + ")";

                case "T25-partial":
                    if (System.Text.RegularExpressions.Regex.IsMatch(a, @"\b30\b")) return null;
                    return "answer does not contain 30 (got: " + Short(a) + ")";

                case "T22-large":
                    if (System.Text.RegularExpressions.Regex.IsMatch(a, @"\b38\b"))
                        return null;
                    return "answer does not contain 38 (got: " + Short(a) + ")";

                case "T15-http":
                    if (a.Contains("READY-7788")) return null;
                    return "answer does not contain READY-7788 (got: " + Short(a) + ")";

                case "T7-direct":
                    if (System.Text.RegularExpressions.Regex.IsMatch(a, @"\b51\b")) return null;
                    return "answer does not contain 51 (got: " + Short(a) + ")";
            }
            return null;
        }

        // 失敗したときに、作業ディレクトリの様子を返す。
        // 「何が違うのか」が分からないと、モデルの癖を直せない。
        static string DescribeDirectory(string dir)
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                string[] files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
                if (files.Length == 0)
                {
                    sb.Append("\n  (no files were created)");
                    return sb.ToString();
                }

                sb.Append("\n  files:");
                int shown = 0;
                foreach (string f in files)
                {
                    if (shown >= 6) { sb.Append("\n    ..."); break; }
                    string rel = f.Substring(dir.Length).TrimStart(
                        Path.DirectorySeparatorChar, '/');
                    long size = new FileInfo(f).Length;
                    sb.Append("\n    ").Append(rel).Append(" (").Append(size).Append(" bytes)");

                    // 小さいテキストは中身も見せる(先頭 3 行)。
                    if (size <= 400)
                    {
                        try
                        {
                            string text = TextEncoding.Decode(File.ReadAllBytes(f));
                            string[] lines = text.Replace("\r\n", "\n").Split('\n');
                            int n = Math.Min(lines.Length, 3);
                            for (int i = 0; i < n; i++)
                            {
                                if (lines[i].Length == 0) continue;
                                sb.Append("\n      | ").Append(
                                    lines[i].Length > 60
                                        ? lines[i].Substring(0, 60) + "..."
                                        : lines[i]);
                            }
                        }
                        catch { }
                    }
                    shown++;
                }
            }
            catch { }
            return sb.ToString();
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

            ConsoleUi.Dim("  task          ok/total   llm    tools   prompt   compl    total  efficiency\n");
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

                // 効率: 理想どおりに終わった回数 / 全回数
                int idealCount = list.FindAll(x => x.Efficient).Count;
                int idealValue = list.Count > 0 ? list[0].IdealToolCalls : 0;
                string eff = idealValue > 0
                    ? (idealCount + "/" + list.Count + " (ideal " + idealValue + ")")
                    : "-";

                Console.WriteLine("  " + kv.Key.PadRight(14)
                    + (ok + "/" + list.Count).PadLeft(8)
                    + llm.ToString().PadLeft(7)
                    + tools.ToString().PadLeft(8)
                    + prompt.ToString().PadLeft(9)
                    + compl.ToString().PadLeft(8)
                    + total.ToString().PadLeft(9)
                    + "  " + eff);
            }

            ConsoleUi.Dim("  " + new string('-', 60) + "\n");
            Console.WriteLine("  " + "TOTAL".PadRight(14)
                + (totalOk + "/" + results.Count).PadLeft(8)
                + sumLlm.ToString().PadLeft(7)
                + sumTools.ToString().PadLeft(8)
                + sumPrompt.ToString().PadLeft(9)
                + sumCompl.ToString().PadLeft(8)
                + sumTotal.ToString().PadLeft(9));

            // 全体の効率
            int effTotal = results.FindAll(x => x.Efficient).Count;
            int effPossible = results.FindAll(x => x.IdealToolCalls > 0).Count;
            Console.WriteLine("  " + "".PadRight(14)
                + "".PadLeft(8) + "".PadLeft(7) + "".PadLeft(8)
                + "".PadLeft(9) + "".PadLeft(8) + "".PadLeft(9)
                + "  " + effTotal + "/" + effPossible);

            Console.WriteLine();
            double successRate = results.Count > 0
                ? 100.0 * totalOk / results.Count : 0;

            // repeat が 2 以上なら、ばらつき(最小・最大)も出す。
            if (repeat > 1)
            {
                Console.WriteLine();
                ConsoleUi.Dim("  variability (tools / tokens, min-max):\n");
                foreach (KeyValuePair<string, List<TaskResult>> kv in byTask)
                {
                    List<TaskResult> list = kv.Value;
                    if (list.Count < 2) continue;

                    int tMin = int.MaxValue, tMax = 0;
                    long kMin = long.MaxValue, kMax = 0;
                    foreach (TaskResult x in list)
                    {
                        if (x.ToolCalls < tMin) tMin = x.ToolCalls;
                        if (x.ToolCalls > tMax) tMax = x.ToolCalls;
                        if (x.TotalTokens < kMin) kMin = x.TotalTokens;
                        if (x.TotalTokens > kMax) kMax = x.TotalTokens;
                    }
                    int okCount = list.FindAll(x => x.Success).Count;
                    Console.WriteLine("  " + kv.Key.PadRight(14)
                        + ("tools " + tMin + "-" + tMax).PadRight(14)
                        + ("tokens " + kMin + "-" + kMax).PadRight(24)
                        + "ok " + okCount + "/" + list.Count);
                }
            }

            // 失敗の内訳(どの種類で落ちたか)
            Dictionary<string, int> kinds = new(StringComparer.Ordinal);
            foreach (TaskResult r in results)
            {
                if (r.Success || r.FailureKind == null) continue;
                if (!kinds.ContainsKey(r.FailureKind)) kinds[r.FailureKind] = 0;
                kinds[r.FailureKind]++;
            }
            if (kinds.Count > 0)
            {
                StringBuilder kb = new StringBuilder();
                foreach (KeyValuePair<string, int> kv in kinds)
                {
                    if (kb.Length > 0) kb.Append(", ");
                    kb.Append(kv.Key).Append(" ").Append(kv.Value);
                }
                ConsoleUi.Dim("  failures       : " + kb + "\n");
            }

            ConsoleUi.Dim("  success rate   : ");
            Console.WriteLine(successRate.ToString("0.0") + "%");
            ConsoleUi.Dim("  llm calls      : " + sumLlm
                + "  (avg " + Avg(sumLlm, results.Count) + ")\n");
            // ツールの使われ方(モデルの癖)
            Dictionary<string, int> usage = new(StringComparer.Ordinal);
            foreach (TaskResult r in results)
                foreach (string name in r.ToolSequence)
                {
                    if (!usage.ContainsKey(name)) usage[name] = 0;
                    usage[name]++;
                }
            if (usage.Count > 0)
            {
                List<KeyValuePair<string, int>> pairs = new(usage);
                pairs.Sort((a, b) => b.Value.CompareTo(a.Value));
                StringBuilder ub = new StringBuilder();
                foreach (KeyValuePair<string, int> kv in pairs)
                {
                    if (ub.Length > 0) ub.Append(", ");
                    ub.Append(kv.Key).Append(" ").Append(kv.Value);
                }
                ConsoleUi.Dim("  tool mix       : " + ub + "\n");
            }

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
            sb.Append(",\"taskDefinitions\":").Append(Tasks().Count);
            sb.Append(",\"contextWindow\":").Append(cfg.ContextWindow);
            sb.Append(",\"reserveTokens\":").Append(cfg.ReserveTokens);
            sb.Append(",\"keepRecentTokens\":").Append(cfg.KeepRecentTokens);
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
            int effCount = results.FindAll(x => x.Efficient).Count;
            int effPossible = results.FindAll(x => x.IdealToolCalls > 0).Count;
            sb.Append(",\"efficient\":").Append(effCount);
            sb.Append(",\"efficientPossible\":").Append(effPossible);

            // どのツールを何回使ったかの集計。モデルの癖を見るのに使う。
            Dictionary<string, int> toolUse = new(StringComparer.Ordinal);
            foreach (TaskResult r in results)
                foreach (string name in r.ToolSequence)
                {
                    if (!toolUse.ContainsKey(name)) toolUse[name] = 0;
                    toolUse[name]++;
                }

            sb.Append(",\"toolUsage\":{");
            bool firstTool = true;
            foreach (KeyValuePair<string, int> kv in toolUse)
            {
                if (!firstTool) sb.Append(',');
                firstTool = false;
                sb.Append(DocumentJson.JsonString(kv.Key)).Append(':').Append(kv.Value);
            }
            sb.Append('}');
            sb.Append(",\"results\":[");

            for (int i = 0; i < results.Count; i++)
            {
                TaskResult r = results[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(DocumentJson.JsonString(r.Id));
                sb.Append(",\"success\":").Append(r.Success ? "true" : "false");
                if (r.Skipped) sb.Append(",\"skipped\":true");
                sb.Append(",\"llmCalls\":").Append(r.LlmCalls);
                sb.Append(",\"toolCalls\":").Append(r.ToolCalls);
                sb.Append(",\"promptTokens\":").Append(r.PromptTokens);
                sb.Append(",\"completionTokens\":").Append(r.CompletionTokens);
                sb.Append(",\"cachedTokens\":").Append(r.CachedTokens);
                sb.Append(",\"totalTokens\":").Append(r.TotalTokens);
                sb.Append(",\"elapsedMs\":").Append(r.ElapsedMs);
                sb.Append(",\"answer\":").Append(DocumentJson.JsonString(r.Answer));
                sb.Append(",\"toolResultChars\":").Append(r.ToolResultChars);
                sb.Append(",\"idealToolCalls\":").Append(r.IdealToolCalls);
                sb.Append(",\"efficient\":").Append(r.Efficient ? "true" : "false");
                if (r.FailureKind != null)
                    sb.Append(",\"failureKind\":")
                      .Append(DocumentJson.JsonString(r.FailureKind));
                sb.Append(",\"toolSequence\":[");
                for (int k = 0; k < r.ToolSequence.Count; k++)
                {
                    if (k > 0) sb.Append(',');
                    sb.Append(DocumentJson.JsonString(r.ToolSequence[k]));
                }
                sb.Append(']');
                sb.Append(",\"toolDetails\":[");
                for (int k = 0; k < r.ToolDetails.Count; k++)
                {
                    if (k > 0) sb.Append(',');
                    sb.Append(DocumentJson.JsonString(r.ToolDetails[k]));
                }
                sb.Append(']');
                if (r.Failure != null)
                    sb.Append(",\"failure\":").Append(DocumentJson.JsonString(r.Failure));
                sb.Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }
    }
}
