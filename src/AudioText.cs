// ---------------------------------------------------------------------------
//  tau - コンソール上で動く AI エージェント
//
//  AudioText - 音声ファイルから文字起こしを作る
//
//  OpenAI 互換の /audio/transcriptions を呼ぶ。ローカルで音声認識を
//  行うわけではないので、モデル(whisper-1 など)を提供する API が要る。
//
//  tau の設定(llmApiUrl / llmApiKey)をそのまま使う。
//  llmApiUrl が .../v1/chat/completions なら .../v1/audio/transcriptions を
//  組み立てる。別の場所を指す場合は audioApiUrl で指定できる。
// ---------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;

namespace Tau
{
    static class AudioText
    {
        // API が受け付ける 1 ファイルの上限(OpenAI は 25MB)。
        // 超える場合は 25MB 未満に分けて送る。
        const long MAX_UPLOAD = 25L * 1024 * 1024;

        // 分割したときに、区間の時刻を補正するための秒数。
        // (mp3 のビットレートからおおよそを出す)

        // 対応する拡張子。
        static readonly string[] SUPPORTED =
        {
            ".mp3", ".mp4", ".m4a", ".wav", ".webm", ".ogg", ".oga", ".flac", ".opus",
        };

        /// <summary>この拡張子を扱えるか。</summary>
        public static bool IsSupported(string path)
        {
            string ext = Path.GetExtension(path ?? "").ToLowerInvariant();
            foreach (string e in SUPPORTED) if (e == ext) return true;
            return false;
        }

        /// <summary>扱える拡張子の一覧(メッセージ用)。</summary>
        public static string SupportedList()
        {
            return string.Join(", ", SUPPORTED);
        }

        // 文字起こし API の URL を組み立てる。
        //
        //   https://api.openai.com/v1/chat/completions
        //     → https://api.openai.com/v1/audio/transcriptions
        //
        // 末尾が /chat/completions でなければ、audioApiUrl をそのまま使う。
        public static string TranscriptionsUrl(Config cfg)
        {
            if (cfg == null) return "";

            // 明示指定があればそれを使う
            string audio = cfg.AudioApiUrl;
            if (!string.IsNullOrEmpty(audio) && audio.Trim().Length > 0) return audio.Trim();

            string url = (cfg.ApiBaseUrl ?? "").Trim();
            if (url.Length == 0) return "";

            const string suffix = "/chat/completions";
            if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return url.Substring(0, url.Length - suffix.Length) + "/audio/transcriptions";

            // 想定外の URL。そのまま返し、呼び出し側で失敗させる。
            return url;
        }

        // ---------------- 実行 ----------------

        /// <summary>
        /// 音声を文字起こしする。失敗したら Text が null で Error が入る。
        /// wantSegments が true なら、時刻付きの区間も取りに行く。
        /// </summary>
        public static DocumentJson.Result Read(Config cfg, string path,
                                               string language, bool wantSegments)
        {
            DocumentJson.Result r = new();

            if (string.IsNullOrEmpty(path) || path.Trim().Length == 0)
            {
                r.Error = "path is not specified";
                return r;
            }
            path = path.Trim();

            if (!File.Exists(path))
            {
                r.Error = "file does not exist: " + path;
                return r;
            }

            if (!IsSupported(path))
            {
                r.Error = "unsupported file type: " + Path.GetExtension(path)
                    + " (audio2text handles " + SupportedList() + ")";
                return r;
            }

            string url = TranscriptionsUrl(cfg);
            if (url.Length == 0)
            {
                r.Error = "the transcription API URL is not set";
                return r;
            }

            FileInfo fi = new(path);
            if (fi.Length == 0)
            {
                r.Error = "the file is empty: " + path;
                return r;
            }

            if (cfg == null || string.IsNullOrEmpty(cfg.SecretKey)
                || cfg.SecretKey.Trim().Length == 0)
            {
                r.Error = "no API key is set. Add one with `tau --config set llmApiKey <key>`,"
                    + " or set LLM_API_KEY.";
                return r;
            }

            // 25MB 以下ならそのまま送る
            if (fi.Length <= MAX_UPLOAD)
            {
                return SendOnce(cfg, url, path, language, wantSegments);
            }

            // 大きい場合は分割する。mp3 は分割しても単体で再生できるが、
            // 区間の時刻は自前で補正する必要がある。
            return SendSplit(cfg, url, path, language, fi.Length);
        }

        // 1 回で送る。
        static DocumentJson.Result SendOnce(Config cfg, string url, string path,
                                            string language, bool wantSegments)
        {
            DocumentJson.Result r = new();

            try
            {
                byte[] audio = File.ReadAllBytes(path);

                using HttpResponseMessage resp = Post(cfg, url, audio,
                    Path.GetFileName(path), language, wantSegments);

                string body = resp.Content.ReadAsStringAsync().Result;

                if (!resp.IsSuccessStatusCode)
                {
                    r.Error = DescribeError(resp, body);
                    return r;
                }

                ParseResponse(body, r);
                if (r.Text == null) r.Error = "the API returned no text";
                return r;
            }
            catch (Exception ex)
            {
                r.Error = "could not transcribe the audio: " + ex.Message;
                return r;
            }
        }

        // 25MB を超えるファイルを分けて送る。
        //
        // mp3 は ID3 タグとフレームの並びなので、単純にバイトで切ると
        // 途中のフレームが壊れて再生できないことがある。ここでは
        // 「およそ等分した範囲を、フレーム境界と思われる位置で切る」。
        // 完全なデコーダを持たないため、区切りの時刻はビットレートから概算する。
        static DocumentJson.Result SendSplit(Config cfg, string url, string path,
                                             string language, long length)
        {
            DocumentJson.Result r = new();

            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".mp3")
            {
                r.Error = "the file is larger than 25MB (" + (length / 1024 / 1024)
                    + "MB) and only .mp3 can be split automatically."
                    + " Convert it to a smaller file first (for example with ffmpeg).";
                return r;
            }

            int parts = (int)((length + MAX_UPLOAD - 1) / MAX_UPLOAD);
            if (parts < 1) parts = 1;

            // 分割した各部分の長さ(秒)。ビットレートから出す。
            double totalSeconds = EstimateSeconds(path, length);

            StringBuilder all = new();
            List<DocumentJson.Segment> segments = new();

            byte[] data = File.ReadAllBytes(path);
            int chunk = (int)((length + parts - 1) / parts);

            for (int i = 0; i < parts; i++)
            {
                int start = i * chunk;
                int end = Math.Min((int)length, start + chunk);
                if (start >= end) break;

                // 先頭以外はフレーム境界らしい位置まで進める
                if (i > 0) start = FindFrameStart(data, start, end);

                int len = end - start;
                if (len <= 0) continue;

                byte[] slice = new byte[len];
                Buffer.BlockCopy(data, start, slice, 0, len);

                double offset = totalSeconds * start / (double)length;

                DocumentJson.Result one = SendOnce(cfg, url,
                    Path.GetFileNameWithoutExtension(path) + "-part" + (i + 1) + ext,
                    language, true, slice);

                if (one.Text == null)
                {
                    // 1 つでも失敗したら、そこまでの結果と理由を返す
                    r.Error = "part " + (i + 1) + " of " + parts + " failed: " + one.Error;
                    if (all.Length > 0)
                    {
                        r.Text = all.ToString().Trim();
                        r.Segments = segments;
                    }
                    return r;
                }

                if (all.Length > 0) all.Append('\n');
                all.Append(one.Text.Trim());

                if (one.Segments != null)
                {
                    foreach (DocumentJson.Segment g in one.Segments)
                    {
                        segments.Add(new DocumentJson.Segment
                        {
                            Start = g.Start + offset,
                            End = g.End + offset,
                            Text = g.Text,
                        });
                    }
                }
            }

            r.Text = all.ToString().Trim();
            r.Segments = segments;
            r.DurationSeconds = totalSeconds;
            return r;
        }

        // 分割した部分を送る版(SendOnce のバイト列を受け取る形)。
        static DocumentJson.Result SendOnce(Config cfg, string url, string fileName,
                                            string language, bool wantSegments, byte[] audio)
        {
            DocumentJson.Result r = new();

            try
            {
                using HttpResponseMessage resp = Post(cfg, url, audio, fileName,
                    language, wantSegments);
                string body = resp.Content.ReadAsStringAsync().Result;

                if (!resp.IsSuccessStatusCode)
                {
                    r.Error = DescribeError(resp, body);
                    return r;
                }

                ParseResponse(body, r);
                if (r.Text == null) r.Error = "the API returned no text";
                return r;
            }
            catch (Exception ex)
            {
                r.Error = "could not transcribe the audio: " + ex.Message;
                return r;
            }
        }

        // multipart/form-data で POST する。
        static HttpResponseMessage Post(Config cfg, string url, byte[] audio,
                                        string fileName, string language, bool wantSegments)
        {
            // プロキシの設定は LlmClient と同じ規則で適用する。
            SocketsHttpHandler handler = new();
            ProxyHelper.ApplyHttp(handler, cfg);

            HttpClient http = new(handler);
            http.Timeout = TimeSpan.FromMinutes(10);

            using MultipartFormDataContent form = new();

            ByteArrayContent file = new(audio);
            file.Headers.ContentType = new MediaTypeHeaderValue(ContentTypeOf(fileName));
            form.Add(file, "file", fileName);

            form.Add(new StringContent(string.IsNullOrEmpty(cfg.AudioModel)
                ? "whisper-1" : cfg.AudioModel), "model");

            if (!string.IsNullOrEmpty(language) && language.Trim().Length > 0)
                form.Add(new StringContent(language.Trim()), "language");

            // 時刻付きの区間が要る場合は verbose_json を頼む。
            // whisper-1 だけが対応するので、それ以外のモデルでは text にする。
            if (wantSegments) form.Add(new StringContent("verbose_json"), "response_format");

            HttpRequestMessage req = new(HttpMethod.Post, url) { Content = form };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.SecretKey);

            HttpResponseMessage resp = http.Send(req, HttpCompletionOption.ResponseContentRead);
            return resp;
        }

        // 拡張子から Content-Type を決める。
        static string ContentTypeOf(string fileName)
        {
            switch (Path.GetExtension(fileName ?? "").ToLowerInvariant())
            {
                case ".mp3": return "audio/mpeg";
                case ".mp4": return "audio/mp4";
                case ".m4a": return "audio/mp4";
                case ".wav": return "audio/wav";
                case ".webm": return "audio/webm";
                case ".ogg":
                case ".oga": return "audio/ogg";
                case ".flac": return "audio/flac";
                case ".opus": return "audio/opus";
                default: return "application/octet-stream";
            }
        }

        // API の応答を読む。
        //
        //   {"text":"..."}                     … response_format=json
        //   {"text":"...","segments":[...]}    … verbose_json
        static void ParseResponse(string body, DocumentJson.Result r)
        {
            if (string.IsNullOrEmpty(body)) return;

            Dictionary<string, object> d = null;
            try { d = Json.Parse(body) as Dictionary<string, object>; }
            catch { }

            if (d == null)
            {
                // JSON でないなら、そのまま本文とみなす
                r.Text = body.Trim();
                return;
            }

            if (d.ContainsKey("error"))
            {
                r.Error = DescribeJsonError(d);
                return;
            }

            if (d.ContainsKey("text"))
            {
                string t = Json.AsString(d["text"]);
                r.Text = t.Trim();
            }

            if (d.ContainsKey("language")) r.Language = Json.AsString(d["language"]);
            if (d.ContainsKey("duration")) r.DurationSeconds = Json.AsDouble(d["duration"]);

            if (d.ContainsKey("segments") && d["segments"] is List<object> list)
            {
                r.Segments = new List<DocumentJson.Segment>();
                foreach (object o in list)
                {
                    Dictionary<string, object> g = o as Dictionary<string, object>;
                    if (g == null) continue;

                    DocumentJson.Segment seg = new();
                    seg.Start = g.ContainsKey("start") ? Json.AsDouble(g["start"]) : 0;
                    seg.End = g.ContainsKey("end") ? Json.AsDouble(g["end"]) : seg.Start;
                    seg.Text = g.ContainsKey("text") ? Json.AsString(g["text"]).Trim() : "";
                    r.Segments.Add(seg);
                }
                if (r.Segments.Count == 0) r.Segments = null;
            }
        }

        // エラーの説明を作る。
        static string DescribeError(HttpResponseMessage resp, string body)
        {
            int code = (int)resp.StatusCode;

            string detail = "";
            try
            {
                Dictionary<string, object> d = Json.Parse(body) as Dictionary<string, object>;
                if (d != null) detail = DescribeJsonError(d);
                else detail = body.Trim();
            }
            catch { detail = body.Trim(); }

            if (detail.Length > 300) detail = detail.Substring(0, 300) + "...";

            StringBuilder sb = new();
            sb.Append("the transcription API returned HTTP ").Append(code);

            if (code == 401)
                sb.Append(". Check the API key (`tau --config set llmApiKey <key>`)");
            else if (code == 404)
                sb.Append(". Check the URL (`tau --config show` shows llmApiUrl);"
                    + " audio2text calls /audio/transcriptions");
            else if (code == 413)
                sb.Append(". The file is too large for the API");
            else if (code == 429)
                sb.Append(". Rate limited; try again later");

            if (detail.Length > 0) sb.Append(": ").Append(detail);
            return sb.ToString();
        }

        static string DescribeJsonError(Dictionary<string, object> d)
        {
            if (!d.ContainsKey("error")) return "";

            object e = d["error"];
            Dictionary<string, object> ed = e as Dictionary<string, object>;
            if (ed != null && ed.ContainsKey("message")) return Json.AsString(ed["message"]);
            return Json.AsString(e);
        }

        // ---------------- mp3 の分割 ----------------

        // mp3 のフレーム先頭らしい位置を探す。
        //
        // MPEG のフレームヘッダは 11 個の 1 が並ぶ(0xFF, 上位 3 ビットが 111)。
        // その並びが出てくるところまで進める。
        static int FindFrameStart(byte[] data, int start, int end)
        {
            for (int i = start; i < end - 1 && i < data.Length - 1; i++)
            {
                if (data[i] == 0xFF && (data[i + 1] & 0xE0) == 0xE0) return i;
            }
            return start;
        }

        // 音声の長さ(秒)を概算する。
        //
        // mp3 のビットレートはヘッダから読めるので、全体のサイズから
        // おおよその秒数を出す。正確ではないが、分割時の時刻補正に使う。
        static double EstimateSeconds(string path, long length)
        {
            try
            {
                byte[] head = new byte[Math.Min(length, 64 * 1024)];
                using (FileStream fs = File.OpenRead(path))
                {
                    int n = fs.Read(head, 0, head.Length);
                    if (n <= 0) return 0;
                }

                int bitrate = Mp3Bitrate(head, 0);
                if (bitrate <= 0) return 0;

                // ビットレートは kbps。バイト数 / (kbps*1000/8)
                return length * 8.0 / (bitrate * 1000.0);
            }
            catch { return 0; }
        }

        // mp3 の最初のフレームからビットレート(kbps)を読む。分からなければ 0。
        static int Mp3Bitrate(byte[] data, int start)
        {
            // ID3v2 タグがあれば読み飛ばす
            int i = start;
            if (data.Length > 10 && data[0] == 'I' && data[1] == 'D' && data[2] == '3')
            {
                int size = ((data[6] & 0x7F) << 21) | ((data[7] & 0x7F) << 14)
                    | ((data[8] & 0x7F) << 7) | (data[9] & 0x7F);
                i = 10 + size;
                if (i >= data.Length) return 0;
            }

            // フレームヘッダを探す
            for (; i < data.Length - 3; i++)
            {
                if (data[i] != 0xFF || (data[i + 1] & 0xE0) != 0xE0) continue;

                int version = (data[i + 1] >> 3) & 0x03;   // 3 = MPEG1, 2 = MPEG2
                int layer = (data[i + 1] >> 1) & 0x03;     // 1 = Layer III
                int brIndex = (data[i + 2] >> 4) & 0x0F;
                if (brIndex == 0 || brIndex == 15) continue;

                if (version == 3 && layer == 1)
                {
                    // MPEG1 Layer III
                    int[] table = { 0, 32, 40, 48, 56, 64, 80, 96, 112,
                                    128, 160, 192, 224, 256, 320, 0 };
                    return table[brIndex];
                }
                if ((version == 2 || version == 0) && layer == 1)
                {
                    // MPEG2 / MPEG2.5 Layer III
                    int[] table = { 0, 8, 16, 24, 32, 40, 48, 56, 64,
                                    80, 96, 112, 128, 144, 160, 0 };
                    return table[brIndex];
                }
                return 0;
            }
            return 0;
        }

        // ---------------- 字幕 ----------------

        /// <summary>区間を SRT 字幕にする。区間が無ければ null。</summary>
        public static string ToSrt(DocumentJson.Result r)
        {
            if (r == null || r.Segments == null || r.Segments.Count == 0) return null;

            StringBuilder sb = new();
            int n = 0;
            foreach (DocumentJson.Segment g in r.Segments)
            {
                if (string.IsNullOrEmpty(g.Text)) continue;
                n++;
                sb.Append(n).Append('\n');
                sb.Append(SrtTime(g.Start)).Append(" --> ").Append(SrtTime(g.End)).Append('\n');
                sb.Append(g.Text).Append("\n\n");
            }
            return n > 0 ? sb.ToString() : null;
        }

        // 00:00:01,500 の形。
        static string SrtTime(double seconds)
        {
            if (seconds < 0) seconds = 0;
            if (double.IsNaN(seconds) || double.IsInfinity(seconds)) seconds = 0;

            int total = (int)Math.Round(seconds * 1000);
            int ms = total % 1000;
            int s = (total / 1000) % 60;
            int m = (total / 60000) % 60;
            int h = total / 3600000;

            return h.ToString("D2") + ":" + m.ToString("D2") + ":"
                + s.ToString("D2") + "," + ms.ToString("D3");
        }
    }
}
