using System.Text;
using Tau;

namespace Tau.Tests
{
    public class TextEncodingTests
    {
        // BOM を付けたバイト列を作る(GetBytes は BOM を付けないため)。
        static byte[] WithBom(Encoding enc, string text)
        {
            byte[] preamble = enc.GetPreamble();
            byte[] body = enc.GetBytes(text);
            byte[] r = new byte[preamble.Length + body.Length];
            Buffer.BlockCopy(preamble, 0, r, 0, preamble.Length);
            Buffer.BlockCopy(body, 0, r, preamble.Length, body.Length);
            return r;
        }

        static byte[] Bytes(params int[] values)
        {
            byte[] b = new byte[values.Length];
            for (int i = 0; i < values.Length; i++) b[i] = (byte)values[i];
            return b;
        }

        // ---- 判定 ----

        [Fact]
        public void DetectsPlainUtf8()
        {
            byte[] data = new UTF8Encoding(false).GetBytes("名前=太郎\n");
            Assert.Equal(TextEncoding.Kind.Utf8,
                TextEncoding.Detect(data, data.Length));
        }

        [Fact]
        public void DetectsUtf8WithBom()
        {
            byte[] data = WithBom(new UTF8Encoding(true), "名前=太郎\n");
            Assert.Equal(TextEncoding.Kind.Utf8Bom,
                TextEncoding.Detect(data, data.Length));
        }

        [Fact]
        public void DetectsUtf16LeAndBe()
        {
            byte[] le = WithBom(Encoding.Unicode, "名前=太郎\n");
            Assert.Equal(TextEncoding.Kind.Utf16Le,
                TextEncoding.Detect(le, le.Length));

            byte[] be = WithBom(Encoding.BigEndianUnicode, "名前=太郎\n");
            Assert.Equal(TextEncoding.Kind.Utf16Be,
                TextEncoding.Detect(be, be.Length));
        }

        [Fact]
        public void DetectsShiftJis()
        {
            // 「名前=太郎」の Shift-JIS
            byte[] data = Bytes(0x96, 0xBC, 0x91, 0x4F, 0x3D, 0x91, 0xBE, 0x98, 0x59, 0x0A);
            Assert.Equal(TextEncoding.Kind.ShiftJis,
                TextEncoding.Detect(data, data.Length));
        }

        [Fact]
        public void DetectsAsciiAsUtf8()
        {
            byte[] data = new UTF8Encoding(false).GetBytes("hello\n");
            Assert.Equal(TextEncoding.Kind.Utf8,
                TextEncoding.Detect(data, data.Length));
        }

        // ---- 復号 ----

        [Fact]
        public void DecodesUtf8()
        {
            byte[] data = new UTF8Encoding(false).GetBytes("名前=太郎\n");
            Assert.Equal("名前=太郎\n", TextEncoding.Decode(data));
        }

        [Fact]
        public void DecodesUtf8BomWithoutKeepingTheBom()
        {
            byte[] data = WithBom(new UTF8Encoding(true), "名前=太郎\n");
            string text = TextEncoding.Decode(data);
            Assert.Equal("名前=太郎\n", text);
            // 先頭が BOM でないこと(IndexOf で確かめる。
            // xUnit の DoesNotContain は環境によって挙動が違うため)。
            Assert.True(text.IndexOf('\uFEFF') < 0,
                "the decoded text still starts with a BOM");
        }

        [Fact]
        public void DecodesUtf16()
        {
            byte[] le = WithBom(Encoding.Unicode, "名前=太郎\n");
            Assert.Equal("名前=太郎\n", TextEncoding.Decode(le));

            byte[] be = WithBom(Encoding.BigEndianUnicode, "名前=太郎\n");
            Assert.Equal("名前=太郎\n", TextEncoding.Decode(be));
        }

        [Fact]
        public void DecodesShiftJis()
        {
            byte[] data = Bytes(0x96, 0xBC, 0x91, 0x4F, 0x3D, 0x91, 0xBE, 0x98, 0x59, 0x0A);
            Assert.Equal("名前=太郎\n", TextEncoding.Decode(data));
        }

        [Fact]
        public void DecodesShiftJisHalfWidthKatakana()
        {
            // 0xB1 0xB2 0xB3 = ｱｲｳ
            byte[] data = Bytes(0xB1, 0xB2, 0xB3, 0x0A);
            Assert.Equal("ｱｲｳ\n", TextEncoding.Decode(data));
        }

        [Fact]
        public void DecodesShiftJisAsciiMixed()
        {
            // ASCII と日本語が混ざっていても読める。
            byte[] data = Bytes(
                (byte)'k', (byte)'=', 0x92, 0x6C, 0x0A);   // k=値
            Assert.Equal("k=値\n", TextEncoding.Decode(data));
        }

        [Fact]
        public void DecodesEmptyInput()
        {
            Assert.Equal("", TextEncoding.Decode(new byte[0]));
        }

        // ---- 符号化 ----

        [Fact]
        public void EncodesShiftJis()
        {
            byte[] data = TextEncoding.EncodeForTest("名前=太郎\n");
            byte[] expected = Bytes(0x96, 0xBC, 0x91, 0x4F, 0x3D, 0x91, 0xBE, 0x98, 0x59, 0x0A);
            Assert.Equal(expected, data);
        }

        [Fact]
        public void ShiftJisRoundTrip()
        {
            string text = "名前=太郎\n都市=東京\nｱｲｳ\nABC\n";
            byte[] data = TextEncoding.EncodeForTest(text);
            Assert.Equal(text, TextEncoding.Decode(data));
        }

        [Fact]
        public void ShiftJisReplacesUnknownCharactersInsteadOfFailing()
        {
            // Shift-JIS に無い文字（絵文字）は '?' になる。例外は投げない。
            byte[] data = TextEncoding.EncodeForTest("a😀b");
            Assert.Equal("a?b", TextEncoding.Decode(data));
        }
    }
}
