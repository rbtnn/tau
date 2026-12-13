using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Tau;

namespace Tau.Tests
{
    /// <summary>
    /// テスト用の OpenAI 互換モックサーバ。
    /// test_tau.py が Python の HTTPServer でやっていたことを C# で行う。
    /// </summary>
    public sealed class MockLlm : IDisposable
    {
        readonly HttpListener listener;
        readonly Thread thread;
        volatile bool running;

        /// <summary>受け取ったリクエストボディ(検証用)。</summary>
        public List<Dictionary<string, object>> Requests { get; } = new();

        /// <summary>ポート番号。</summary>
        public int Port { get; }

        /// <summary>chat/completions の URL。</summary>
        public string Url { get { return "http://127.0.0.1:" + Port + "/v1/chat/completions"; } }

        /// <summary>
        /// 応答を組み立てる関数。
        /// 引数はリクエストの JSON、戻り値は SSE で流す delta の並び。
        /// </summary>
        public Func<Dictionary<string, object>, IEnumerable<Dictionary<string, object>>> Reply;

        /// <summary>
        /// usage を送るか。true なら最後に usage 付きのイベントを 1 つ流す
        /// (実際の API と同じ形)。既定は false で、従来のテストの
        /// 出力を変えない。
        /// </summary>
        public bool SendUsage;

        /// <summary>送る usage の値。</summary>
        public int UsagePrompt = 120;
        public int UsageCompletion = 30;
        public int UsageCached;

        /// <summary>HTTP ステータスを強制的に変える(エラー試験用)。0 なら 200。</summary>
        public int ForceStatus;

        /// <summary>レスポンス本文をそのまま返す(エラー試験用)。null なら通常。</summary>
        public string ForceBody;

        /// <summary>途中で接続を切る(切断試験用)。</summary>
        public bool CutOff;

        public MockLlm()
        {
            Port = FreePort();
            listener = new HttpListener();
            listener.Prefixes.Add("http://127.0.0.1:" + Port + "/");
            listener.Start();
            running = true;
            thread = new Thread(AcceptLoop) { IsBackground = true };
            thread.Start();
        }

        static int FreePort()
        {
            TcpListener probe = new(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        void AcceptLoop()
        {
            while (running)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); }
                catch { if (!running) break; continue; }

                try { Handle(ctx); }
                catch { }
                finally
                {
                    try { ctx.Response.OutputStream.Close(); } catch { }
                    try { ctx.Response.Close(); } catch { }
                }
            }
        }

        void Handle(HttpListenerContext ctx)
        {
            string body = "";
            try
            {
                using StreamReader r = new(ctx.Request.InputStream, Encoding.UTF8);
                body = r.ReadToEnd();
            }
            catch { }

            Dictionary<string, object> req = null;
            try { req = Json.Parse(body) as Dictionary<string, object>; } catch { }
            if (req != null)
            {
                lock (Requests) { Requests.Add(req); }
            }

            HttpListenerResponse res = ctx.Response;

            if (ForceStatus != 0 || ForceBody != null)
            {
                byte[] b = Encoding.UTF8.GetBytes(ForceBody ?? "{}");
                res.StatusCode = ForceStatus != 0 ? ForceStatus : 200;
                res.ContentType = "application/json; charset=utf-8";
                res.ContentLength64 = b.Length;
                res.OutputStream.Write(b, 0, b.Length);
                return;
            }

            IEnumerable<Dictionary<string, object>> deltas;
            try
            {
                deltas = Reply != null
                    ? Reply(req ?? new Dictionary<string, object>())
                    : DefaultReply(req ?? new Dictionary<string, object>());
            }
            catch
            {
                deltas = new List<Dictionary<string, object>>();
            }

            // 要約などの非ストリーミング要求(stream=false)には、
            // ストリーミングではなく通常の JSON を返す。
            bool stream = req != null
                && req.ContainsKey("stream")
                && Json.AsString(req["stream"]) == "true";

            if (!stream)
            {
                // デルタをまとめて 1 つの応答にする。
                string text = "";
                List<object> toolCalls = new();
                foreach (Dictionary<string, object> d in deltas)
                {
                    if (d.ContainsKey("content")) text += Json.AsString(d["content"]);
                    if (d.ContainsKey("tool_calls") && d["tool_calls"] is List<object> tc)
                        toolCalls.AddRange(tc);
                }

                Dictionary<string, object> msg = new();
                msg["role"] = "assistant";
                msg["content"] = text;
                if (toolCalls.Count > 0) msg["tool_calls"] = toolCalls;

                Dictionary<string, object> choice = new();
                choice["index"] = 0;
                choice["message"] = msg;
                choice["finish_reason"] = toolCalls.Count > 0 ? "tool_calls" : "stop";

                Dictionary<string, object> root = new();
                root["id"] = "c";
                root["object"] = "chat.completion";
                root["model"] = "m";
                root["choices"] = new List<object> { choice };

                byte[] jb = Encoding.UTF8.GetBytes(Json.ToString(root));
                res.StatusCode = 200;
                res.ContentType = "application/json; charset=utf-8";
                res.ContentLength64 = jb.Length;
                res.OutputStream.Write(jb, 0, jb.Length);
                return;
            }

            res.StatusCode = 200;
            res.ContentType = "text/event-stream; charset=utf-8";
            res.SendChunked = true;
            Stream o = res.OutputStream;

            foreach (Dictionary<string, object> d in deltas)
            {
                if (CutOff) return;   // 接続を切る(OutputStream は呼び出し側で閉じる)

                Dictionary<string, object> chunk = new();
                chunk["id"] = "c";
                chunk["object"] = "chat.completion.chunk";
                chunk["model"] = "m";
                List<object> choices = new();
                Dictionary<string, object> choice = new();
                choice["index"] = 0;
                choice["delta"] = d;
                choice["finish_reason"] = null;
                choices.Add(choice);
                chunk["choices"] = choices;

                byte[] b = Encoding.UTF8.GetBytes(
                    "data: " + Json.ToString(chunk) + "\n\n");
                o.Write(b, 0, b.Length);
                o.Flush();
            }

            if (!CutOff)
            {
                // usage は最後のイベントに載る(choices は空)。
                if (SendUsage)
                {
                    Dictionary<string, object> u = new();
                    u["prompt_tokens"] = UsagePrompt;
                    u["completion_tokens"] = UsageCompletion;
                    u["total_tokens"] = UsagePrompt + UsageCompletion;
                    if (UsageCached > 0)
                    {
                        Dictionary<string, object> pd = new();
                        pd["cached_tokens"] = UsageCached;
                        u["prompt_tokens_details"] = pd;
                    }

                    Dictionary<string, object> last = new();
                    last["id"] = "c";
                    last["object"] = "chat.completion.chunk";
                    last["model"] = "m";
                    last["choices"] = new List<object>();
                    last["usage"] = u;

                    byte[] ub = Encoding.UTF8.GetBytes(
                        "data: " + Json.ToString(last) + "\n\n");
                    o.Write(ub, 0, ub.Length);
                    o.Flush();
                }

                byte[] done = Encoding.UTF8.GetBytes("data: [DONE]\n\n");
                o.Write(done, 0, done.Length);
                o.Flush();
            }
        }

        /// <summary>既定の応答: 本文を 1 チャンクで返す。</summary>
        public static IEnumerable<Dictionary<string, object>> DefaultReply(
            Dictionary<string, object> req)
        {
            List<Dictionary<string, object>> list = new();
            list.Add(Delta("content", "OK"));
            return list;
        }

        /// <summary>本文だけを返す応答を作る。</summary>
        public static Func<Dictionary<string, object>, IEnumerable<Dictionary<string, object>>>
            Text(string text)
        {
            return req =>
            {
                List<Dictionary<string, object>> list = new();
                list.Add(Delta("content", text));
                return list;
            };
        }

        /// <summary>思考と本文を返す応答を作る。</summary>
        public static Func<Dictionary<string, object>, IEnumerable<Dictionary<string, object>>>
            ThinkThenText(string think, string text)
        {
            return req =>
            {
                List<Dictionary<string, object>> list = new();
                list.Add(Delta("reasoning_content", think));
                list.Add(Delta("content", text));
                return list;
            };
        }

        static Dictionary<string, object> Delta(string key, string value)
        {
            Dictionary<string, object> d = new();
            d[key] = value;
            return d;
        }

        /// <summary>ツール呼び出しの delta を作る。</summary>
        public static Dictionary<string, object> ToolCall(string id, string name, string argsJson,
                                                          int index = 0)
        {
            List<object> calls = new();
            Dictionary<string, object> c = new();
            c["index"] = index;
            c["id"] = id;
            c["type"] = "function";
            Dictionary<string, object> fn = new();
            fn["name"] = name;
            fn["arguments"] = argsJson;
            c["function"] = fn;
            calls.Add(c);

            Dictionary<string, object> d = new();
            d["tool_calls"] = calls;
            return d;
        }

        /// <summary>リクエストに含まれる role=tool のメッセージ数。</summary>
        public static int ToolResultCount(Dictionary<string, object> req)
        {
            if (req == null || !req.ContainsKey("messages")) return 0;
            if (!(req["messages"] is List<object> msgs)) return 0;
            int n = 0;
            foreach (object o in msgs)
            {
                if (o is Dictionary<string, object> m
                    && m.ContainsKey("role")
                    && Json.AsString(m["role"]) == "tool") n++;
            }
            return n;
        }

        /// <summary>最後のツール結果の本文。</summary>
        public static string LastToolContent(Dictionary<string, object> req)
        {
            if (req == null || !req.ContainsKey("messages")) return "";
            if (!(req["messages"] is List<object> msgs)) return "";

            string last = "";
            foreach (object o in msgs)
            {
                if (o is Dictionary<string, object> m
                    && m.ContainsKey("role")
                    && Json.AsString(m["role"]) == "tool")
                    last = m.ContainsKey("content") ? Json.AsString(m["content"]) : "";
            }
            return last;
        }

        /// <summary>受け取ったリクエストを消す。</summary>
        public void ClearRequests()
        {
            lock (Requests) { Requests.Clear(); }
        }

        public void Dispose()
        {
            running = false;
            try { listener.Stop(); } catch { }
            try { listener.Close(); } catch { }
        }
    }
}
