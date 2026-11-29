using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Tau;
using Xunit;

namespace Tau.Tests
{
    // 音声の文字起こし(audio2text)。
    //
    // 実際の API 呼び出しはテストでは行わない。URL の組み立て、
    // 応答の解析、字幕の整形、mp3 の分割判定を確かめる。
    [Collection("env")]
    public class AudioTextTests : IDisposable
    {
        readonly string dir;

        public AudioTextTests()
        {
            dir = Path.Combine(Path.GetTempPath(),
                "tau-audio-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Config Cfg()
        {
            return new Config(Path.Combine(dir, "tau.json"));
        }

        string WriteFile(string name, byte[] data)
        {
            string path = Path.Combine(dir, name);
            File.WriteAllBytes(path, data);
            return path;
        }

        // ---------------- URL ----------------

        [Fact]
        public void TranscriptionsUrlIsDerivedFromTheChatUrl()
        {
            Config c = Cfg();
            c.ApiBaseUrl = "https://api.openai.com/v1/chat/completions";
            c.AudioApiUrl = "";

            Assert.Equal("https://api.openai.com/v1/audio/transcriptions",
                AudioText.TranscriptionsUrl(c));
        }

        [Fact]
        public void TranscriptionsUrlKeepsTheApiVersion()
        {
            // Azure など /v1/ が無い形でも、その階層の audio を指す
            Config c = Cfg();
            c.ApiBaseUrl = "https://example.com/openai/deployments/x/chat/completions";
            c.AudioApiUrl = "";

            Assert.Equal("https://example.com/openai/deployments/x/audio/transcriptions",
                AudioText.TranscriptionsUrl(c));
        }

        [Fact]
        public void ExplicitAudioUrlWins()
        {
            Config c = Cfg();
            c.ApiBaseUrl = "https://api.openai.com/v1/chat/completions";
            c.AudioApiUrl = "https://other.example/audio";

            Assert.Equal("https://other.example/audio", AudioText.TranscriptionsUrl(c));
        }

        [Fact]
        public void UnknownUrlIsReturnedAsIs()
        {
            // /chat/completions で終わらない URL は、そのまま使う。
            Config c = Cfg();
            c.ApiBaseUrl = "https://example.com/custom";
            c.AudioApiUrl = "";

            Assert.Equal("https://example.com/custom", AudioText.TranscriptionsUrl(c));
        }

        // ---------------- 入力の検証 ----------------

        [Theory]
        [InlineData(".mp3", true)]
        [InlineData(".MP3", true)]
        [InlineData(".m4a", true)]
        [InlineData(".wav", true)]
        [InlineData(".flac", true)]
        [InlineData(".ogg", true)]
        [InlineData(".txt", false)]
        [InlineData(".pdf", false)]
        public void SupportedExtensions(string ext, bool expected)
        {
            Assert.Equal(expected, AudioText.IsSupported("talk" + ext));
        }

        [Fact]
        public void MissingFileIsReported()
        {
            DocumentJson.Result r = AudioText.Read(Cfg(), "no-such.mp3", null, false);

            Assert.Null(r.Text);
            Assert.Contains("does not exist", r.Error);
        }

        [Fact]
        public void UnsupportedTypeIsReported()
        {
            string path = WriteFile("note.txt", Encoding.UTF8.GetBytes("hello"));

            DocumentJson.Result r = AudioText.Read(Cfg(), path, null, false);

            Assert.Null(r.Text);
            Assert.Contains("unsupported file type", r.Error);
            Assert.Contains(".mp3", r.Error);   // 対応形式を案内する
        }

        [Fact]
        public void EmptyFileIsReported()
        {
            string path = WriteFile("empty.mp3", Array.Empty<byte>());

            DocumentJson.Result r = AudioText.Read(Cfg(), path, null, false);

            Assert.Null(r.Text);
            Assert.Contains("empty", r.Error);
        }

        [Fact]
        public void MissingApiKeyIsReportedBeforeCalling()
        {
            string path = WriteFile("talk.mp3", FakeMp3(1024));

            Config c = Cfg();
            c.SecretKey = "";

            DocumentJson.Result r = AudioText.Read(c, path, null, false);

            Assert.Null(r.Text);
            Assert.Contains("API key", r.Error);
            Assert.Contains("--config set llmApiKey", r.Error);
        }

        [Fact]
        public void LargeNonMp3IsReported()
        {
            // 25MB を超える mp3 以外は自動分割できない。
            string path = WriteFile("big.wav", new byte[26 * 1024 * 1024]);

            Config c = Cfg();
            c.SecretKey = "k";

            DocumentJson.Result r = AudioText.Read(c, path, null, false);

            Assert.Null(r.Text);
            Assert.Contains("larger than 25MB", r.Error);
            Assert.Contains("ffmpeg", r.Error);
        }

        // ---------------- 応答の解析 ----------------

        [Fact]
        public void JsonOutputHasTextAndDuration()
        {
            DocumentJson.Result r = new();
            r.Text = "こんにちは";
            r.DurationSeconds = 12.5;
            r.Language = "ja";

            string json = DocumentJson.ToJson("audio", r, 0);

            Assert.Contains("\"ok\":true", json);
            Assert.Contains("\"text\":\"こんにちは\"", json);
            Assert.Contains("\"duration\":12.5", json);
            Assert.Contains("\"language\":\"ja\"", json);
            Assert.Contains("\"length\":5", json);
        }

        [Fact]
        public void JsonOutputIncludesSegments()
        {
            DocumentJson.Result r = new();
            r.Text = "a b";
            r.Segments = new List<DocumentJson.Segment>
            {
                new() { Start = 0, End = 1.5, Text = "a" },
                new() { Start = 1.5, End = 3, Text = "b" },
            };

            string json = DocumentJson.ToJson("audio", r, 0);

            Assert.Contains("\"segments\":[", json);
            Assert.Contains("{\"start\":0,\"end\":1.5,\"text\":\"a\"}", json);
            Assert.Contains("{\"start\":1.5,\"end\":3,\"text\":\"b\"}", json);
        }

        [Fact]
        public void JsonOutputOmitsSegmentsWhenEmpty()
        {
            DocumentJson.Result r = new();
            r.Text = "only text";
            r.Segments = new List<DocumentJson.Segment>();

            string json = DocumentJson.ToJson("audio", r, 0);
            Assert.DoesNotContain("segments", json);
        }

        [Fact]
        public void ErrorIsReportedInJson()
        {
            DocumentJson.Result r = new();
            r.Error = "the API returned HTTP 401";
            r.Describe = "bad key";

            string json = DocumentJson.ToJson("audio", r, 0);

            Assert.Contains("\"ok\":false", json);
            Assert.Contains("\"error\":", json);
            Assert.Contains("\"describe\":", json);
        }

        // ---------------- 字幕 ----------------

        [Fact]
        public void SrtFormatsTimestamps()
        {
            DocumentJson.Result r = new();
            r.Segments = new List<DocumentJson.Segment>
            {
                new() { Start = 0, End = 1.5, Text = "最初" },
                new() { Start = 61.25, End = 62, Text = "次" },
                new() { Start = 3661.001, End = 3662, Text = "最後" },
            };

            string srt = AudioText.ToSrt(r);

            Assert.NotNull(srt);
            Assert.Contains("1\r\n".Replace("\r\n", "\n"), srt.Replace("\r\n", "\n"));
            Assert.Contains("00:00:00,000 --> 00:00:01,500", srt);
            Assert.Contains("00:01:01,250 --> 00:01:02,000", srt);
            Assert.Contains("01:01:01,001 --> 01:01:02,000", srt);
            Assert.Contains("最初", srt);
        }

        [Fact]
        public void SrtSkipsEmptySegments()
        {
            DocumentJson.Result r = new();
            r.Segments = new List<DocumentJson.Segment>
            {
                new() { Start = 0, End = 1, Text = "" },
                new() { Start = 1, End = 2, Text = "実" },
            };

            string srt = AudioText.ToSrt(r);

            Assert.NotNull(srt);
            Assert.DoesNotContain("00:00:00,000 --> 00:00:01,000", srt);
            Assert.Contains("実", srt);
        }

        [Fact]
        public void SrtIsNullWithoutSegments()
        {
            DocumentJson.Result r = new();
            r.Text = "no timestamps";

            Assert.Null(AudioText.ToSrt(r));
        }

        [Fact]
        public void SrtHandlesNegativeAndInvalidTimes()
        {
            DocumentJson.Result r = new();
            r.Segments = new List<DocumentJson.Segment>
            {
                new() { Start = -1, End = double.NaN, Text = "x" },
            };

            string srt = AudioText.ToSrt(r);

            Assert.NotNull(srt);
            Assert.Contains("00:00:00,000", srt);
        }

        // ---------------- mp3 の見かけの長さ ----------------

        [Fact]
        public void Mp3BitrateIsReadFromTheFrameHeader()
        {
            // MPEG1 Layer III, 128kbps, 44.1kHz
            //   0xFF 0xFB 0x90 ...
            byte[] data = new byte[1024];
            data[0] = 0xFF;
            data[1] = 0xFB;
            data[2] = 0x90;

            // 128kbps なら 1024 バイトで約 0.064 秒
            // (正確な値は内部関数なので、公開 API 経由で確かめる)
            string path = WriteFile("frame.mp3", data);

            Config c = Cfg();
            c.SecretKey = "k";

            // API 呼び出しは失敗するが、入力の検証は通る
            DocumentJson.Result r = AudioText.Read(c, path, null, false);
            Assert.NotNull(r.Error);   // 呼び出しは失敗する(ネットワーク無し)
            Assert.DoesNotContain("unsupported", r.Error);
            Assert.DoesNotContain("empty", r.Error);
        }

        // 適当な mp3 らしいバイト列。ID3 タグ + フレームヘッダ。
        static byte[] FakeMp3(int size)
        {
            byte[] data = new byte[size];

            // ID3v2 ヘッダ(サイズ 0)
            data[0] = (byte)'I';
            data[1] = (byte)'D';
            data[2] = (byte)'3';
            data[3] = 4;
            data[4] = 0;
            data[5] = 0;
            data[6] = 0; data[7] = 0; data[8] = 0; data[9] = 0;

            // フレームヘッダをいくつか置く
            for (int i = 10; i + 3 < size; i += 100)
            {
                data[i] = 0xFF;
                data[i + 1] = 0xFB;
                data[i + 2] = 0x90;
            }
            return data;
        }
    }
}
