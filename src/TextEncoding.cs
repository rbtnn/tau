// ---------------------------------------------------------------------------
//  TextEncoding - ファイルの文字コードを判定して読み書きする
//
//  File.ReadAllText(path, Encoding.UTF8) は「UTF-8 として読む」ので、
//  Shift-JIS のファイルは文字化けする。書き戻すときも UTF-8 にしてしまい、
//  元の文字コードが失われる。日本語のファイルを扱うとこれが起きる。
//
//  そこで、バイト列から文字コードを判定し、読むときも書くときも
//  同じ文字コードを使う。
//
//  InvariantGlobalization が有効なので Encoding.GetEncoding(932) は
//  使えない。Shift-JIS の対応表を自前で持つ(約 14KB、zlib + Base64)。
// ---------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Tau
{
    static class TextEncoding
    {
        public enum Kind
        {
            Utf8,          // BOM なし UTF-8
            Utf8Bom,       // BOM 付き UTF-8
            Utf16Le,
            Utf16Be,
            ShiftJis,      // CP932
        }

        // ---- 判定 ----

        public static Kind Detect(byte[] data, int length)
        {
            if (length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
                return Kind.Utf8Bom;
            if (length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
                return Kind.Utf16Le;
            if (length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
                return Kind.Utf16Be;

            // 中身が UTF-8 として妥当なら UTF-8。そうでなければ Shift-JIS。
            if (IsValidUtf8(data, length)) return Kind.Utf8;
            return Kind.ShiftJis;
        }

        // UTF-8 として筋が通っているか。
        static bool IsValidUtf8(byte[] data, int length)
        {
            int i = 0;
            while (i < length)
            {
                byte b = data[i];
                if (b < 0x80) { i++; continue; }

                int need;
                int min;
                int cp;
                if ((b & 0xE0) == 0xC0) { need = 1; cp = b & 0x1F; min = 0x80; }
                else if ((b & 0xF0) == 0xE0) { need = 2; cp = b & 0x0F; min = 0x800; }
                else if ((b & 0xF8) == 0xF0) { need = 3; cp = b & 0x07; min = 0x10000; }
                else return false;   // 継続バイトから始まる、または 5 バイト以上

                if (i + need >= length) return false;

                for (int k = 1; k <= need; k++)
                {
                    byte c = data[i + k];
                    if ((c & 0xC0) != 0x80) return false;
                    cp = (cp << 6) | (c & 0x3F);
                }
                if (cp < min) return false;                       // overlong
                if (cp > 0x10FFFF) return false;
                if (cp >= 0xD800 && cp <= 0xDFFF) return false;   // surrogate

                i += need + 1;
            }
            return true;
        }

        // ---- 読み書き ----

        public static byte[] ReadBytes(string path)
        {
            return File.ReadAllBytes(path);
        }

        // 文字列にする。BOM は取り除く。
        public static string Decode(byte[] data, out Kind kind)
        {
            kind = Detect(data, data.Length);

            switch (kind)
            {
                case Kind.Utf8Bom:
                    // BOM を飛ばして読み、念のため残った U+FEFF も取り除く。
                    // Encoding.UTF8 は環境によって BOM の扱いが変わるため、
                    // 明示的に消しておく。
                    return StripBom(new UTF8Encoding(false)
                        .GetString(data, 3, data.Length - 3));
                case Kind.Utf16Le:
                    return Encoding.Unicode.GetString(data, 2, data.Length - 2);
                case Kind.Utf16Be:
                    return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
                case Kind.ShiftJis:
                    return DecodeShiftJis(data, 0, data.Length);
                default:
                    return Encoding.UTF8.GetString(data, 0, data.Length);
            }
        }

        public static string Decode(byte[] data)
        {
            return Decode(data, out _);
        }

        // 元の文字コードで書き戻す。
        public static void WriteFile(string path, string text, Kind kind)
        {
            switch (kind)
            {
                case Kind.Utf8Bom:
                    File.WriteAllBytes(path, Concat(new byte[] { 0xEF, 0xBB, 0xBF },
                                                    Encoding.UTF8.GetBytes(text)));
                    break;
                case Kind.Utf16Le:
                    File.WriteAllBytes(path, Concat(new byte[] { 0xFF, 0xFE },
                                                    Encoding.Unicode.GetBytes(text)));
                    break;
                case Kind.Utf16Be:
                    File.WriteAllBytes(path, Concat(new byte[] { 0xFE, 0xFF },
                                                    Encoding.BigEndianUnicode.GetBytes(text)));
                    break;
                case Kind.ShiftJis:
                    File.WriteAllBytes(path, EncodeShiftJis(text));
                    break;
                default:
                    File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
                    break;
            }
        }

        // 先頭の U+FEFF を取り除く。
        static string StripBom(string s)
        {
            if (s == null) return "";
            while (s.Length > 0 && s[0] == '\uFEFF') s = s.Substring(1);
            return s;
        }

        static byte[] Concat(byte[] a, byte[] b)
        {
            byte[] r = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, r, 0, a.Length);
            Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
            return r;
        }

        // ---- Shift-JIS (CP932) ----

        static Dictionary<int, char> sjisToChar;
        static Dictionary<char, int> charToSjis;

        static void EnsureShiftJis()
        {
            if (sjisToChar != null) return;

            sjisToChar = new Dictionary<int, char>(10000);
            charToSjis = new Dictionary<char, int>(10000);

            // 1 バイト: ASCII と半角カナ(0xA1..0xDF = U+FF61..U+FF9F)
            for (int b = 0; b < 0x80; b++)
                Add(b, (char)b);
            for (int b = 0xA1; b <= 0xDF; b++)
                Add(b, (char)(0xFF61 + (b - 0xA1)));

            // 2 バイト: 埋め込んだ対応表から復元する。
            byte[] raw = Inflate(SJIS_TABLE);
            int i = 0;
            int b1 = 0x81;
            int b2 = 0x40;
            int u = 0;
            while (i < raw.Length)
            {
                b1 += ReadZigZag(raw, ref i);
                b2 += ReadZigZag(raw, ref i);
                u += ReadZigZag(raw, ref i);
                Add((b1 << 8) | b2, (char)u);
            }
        }

        static void Add(int code, char ch)
        {
            sjisToChar[code] = ch;
            // 同じ文字に複数のコードが対応することがある(重複は最初を優先)。
            if (!charToSjis.ContainsKey(ch)) charToSjis[ch] = code;
        }

        static string DecodeShiftJis(byte[] data, int start, int length)
        {
            EnsureShiftJis();

            StringBuilder sb = new StringBuilder(length);
            int i = start;
            int end = start + length;
            while (i < end)
            {
                int b = data[i];

                // 2 バイト文字の先頭か。
                bool lead = (b >= 0x81 && b <= 0x9F) || (b >= 0xE0 && b <= 0xFC);
                if (lead && i + 1 < end)
                {
                    int b2 = data[i + 1];
                    if (b2 >= 0x40 && b2 <= 0xFC && b2 != 0x7F)
                    {
                        if (sjisToChar.TryGetValue((b << 8) | b2, out char ch))
                        {
                            sb.Append(ch);
                            i += 2;
                            continue;
                        }
                    }
                }

                if (sjisToChar.TryGetValue(b, out char one))
                {
                    sb.Append(one);
                }
                else
                {
                    // 対応表にないバイト。読めないものはそのまま残さず、
                    // 置換文字にして「復号できなかった」と分かるようにする。
                    sb.Append('\uFFFD');
                }
                i++;
            }
            return sb.ToString();
        }

        // テスト用。Shift-JIS で符号化する。
        internal static byte[] EncodeForTest(string text) { return EncodeShiftJis(text); }

        static byte[] EncodeShiftJis(string text)
        {
            EnsureShiftJis();

            List<byte> bytes = new List<byte>(text.Length * 2);

            // サロゲートペア(絵文字など)は 1 文字として扱う。
            // char ごとに見ると 2 つ分の '?' になってしまう。
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (char.IsHighSurrogate(ch) && i + 1 < text.Length
                    && char.IsLowSurrogate(text[i + 1]))
                {
                    bytes.Add((byte)'?');
                    i++;
                    continue;
                }
                if (charToSjis.TryGetValue(ch, out int code))
                {
                    if (code < 0x100) bytes.Add((byte)code);
                    else
                    {
                        bytes.Add((byte)(code >> 8));
                        bytes.Add((byte)(code & 0xFF));
                    }
                }
                else
                {
                    // Shift-JIS に無い文字(絵文字など)。
                    // 落とさずに '?' にする(ファイルを壊さない)。
                    bytes.Add((byte)'?');
                }
            }
            return bytes.ToArray();
        }

        // 符号付きの差分を復元する(zigzag 形式)。
        static int ReadZigZag(byte[] data, ref int i)
        {
            int v = ReadVarint(data, ref i);
            return (v & 1) == 0 ? (v >> 1) : -((v + 1) >> 1);
        }

        static int ReadVarint(byte[] data, ref int i)
        {
            int value = 0;
            int shift = 0;
            while (true)
            {
                byte b = data[i++];
                value |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) return value;
                shift += 7;
            }
        }

        static byte[] Inflate(string base64)
        {
            byte[] compressed = Convert.FromBase64String(base64);
            using (MemoryStream input = new MemoryStream(compressed))
            using (DeflateStream ds = new DeflateStream(input, CompressionMode.Decompress))
            using (MemoryStream output = new MemoryStream())
            {
                ds.CopyTo(output);
                return output.ToArray();
            }
        }

        // CP932 の 2 バイト文字の対応表。
        // (b1, b2) の昇順に並べ、前の項目からの差分を varint で持つ。
        static readonly string SJIS_TABLE =
            "7d0NtJZVmTfwp6czTt9TvU01TTVxRFQkJFMzK1MkQjMzM3XM/NbUfJ2ysqYpB/GI"
            + "eEBEREBERERERDoRIiAiIiIiIiIiIiIdifB4RERERKT39993uN53VbOmmZremeVa"
            + "972ffe99ff6va3/cHwdqtd6z31Sr18sxZOZOtXpDrX7jNL+zUmh/S63+mVr9genV"
            + "1UN3oR6+9a9r9Z+lmJhiAar7nBf9lubuSuBtmqb8C0KnqqPtzbX6gwfX6m+t1be/"
            + "St5xtXqPWv2FTarrUzy7TYH57wq1Op5lIfT7zB3V78Lf2vjZYunNd1atlfzfLTeF"
            + "i0e3v8LOw2oNB9bqC7eovrJR+5YUOp/PL94rqO5Sq498d63O0OuGumy6oPSMdj03"
            + "htytMs2J+nY/Do0QwvZCVMy6CpPje6VV5Z3l8pBSdirl+0t5oZ9Jn6/Vf/PpIoU8"
            + "hvTev/bBq/YrMjfj1Qgp5c+L0PdWejdtpvK6LQocx4b4g/vX6s3IViC7TuPb4K76"
            + "kVq9W2G/3kXPWp021/8rTe++ENlL5G3/YFH/V7X6lRXoj/609raNQ95Uf7w+Zw0V"
            + "pP6B491Q+gNd/4H2d7/rTyntbT9PkvzprPvvI6r+y/qH/xt73vCniNl7779Nwv+x"
            + "kgyI32F5738gx3+PnPot9YG/a9GutXrn36Pzd634d7Z87HfMr5tK9vn9Kv5jQH+4"
            + "tQ8/ePi+Mr1Bx5Sn/Fit/jelVP9BITCtmBUrAvXXCVS+Xqt/tMyLSgQH1+qdavW/"
            + "LeX7dnr1TfdUs9zvOvPvabnxHb/f3QrChtlfrNXPqmWEHF0qLNByRq2+b62O80rO"
            + "7VWrmwzZdUCZQOe8Hrd/KJLPrtW/UHvvl2oNd5jYAXGFZWj9obX6Y86+Pf9f5c9V"
            + "vGa2ZiJdOB7pUbz/dpnjTf3vrdWHcuxSp97Zfq50foCg+k5rMu1vMi2vMGdv2eDi"
            + "tYt1Tv1ErT4CuE93rNWXL9f6eFcrBA3DdrZMc2Y9V/rtblkD9sZ/tsTsVKuPOr1W"
            + "v+dBxI99gUyKn0J0y9/X6leJ4LLJOjZao2441+qmPvqHuH+lMpi/Ld1q9SeynizH"
            + "Mv491kcetZK5PcNsAP5Xs4N45ORaPSCojnYuZ+mSD3HdCjZD3VI/iNETuXJSrR5Y"
            + "5/F9zdttCkRhgnp3UKSJ9Cbd43UNBfIEGme9rVYfJ0XIf22TvgfQcW4TBMbd4HrU"
            + "gWw/sVZ/8hYXrXs4xXdiTOl/bK3eDpfpTJgPmyduUVnFkBEA68UH5k/l1xQZPePX"
            + "GC6bqNj4Ja6/p/5yvU24ZAuLp6J/6nLMezKNxYOk8Ur7omaqFyJ54TJ9K25S3NNM"
            + "wsOBtGmCYskugP5KrX4NITc11OqTWbT1WyA4Xnvi/rLxsZVp7dbrtX1wXP2a4pd0"
            + "bOqrexEQ7z0cCZceHaJhApM3AaMPYFbpHGfAjCF4naTdrP8cGDJoBeAHwHKhWF7M"
            + "2KVYmuN4o5V/CA0bZfQsfJv7u7hzjWLqzYrBsF78MRu6Fhd3H2PD9pZaw/D31+oz"
            + "0Y53ria4SWDWqPehINukoSCeoH0TlAawIRBscS513SQebWyd6nqAoA52vZkPvf0+"
            + "PRjxuH0I50iEPDYAVRvzz8UAmGTjbEzbxGg1B7dydgSeSYxvl5gTOgk0dEWiXUre"
            + "209f2+dtSb9Rqz93P+aBH5ffXB/d28V1p7vYtVa/fJCLOei38aP1k2z5FKCIm39+"
            + "rf5QgjhUPjxE3yKEIj7fD4krWDGKS1PgOEA9O6TsaYVmNZiv/DKDoLI3mwCzCOUG"
            + "v5MoGfqBWv0U+sgZqnkpD4+q1Y8UcS0Z2gwYh3Y42iuWuN7+uCJeL/Y7+u/lTnfZ"
            + "/ISL+cQvYd6gg+xJQbN0L2OUEcmHJmqadzNEEyNtV07kyyhMg59VXLpQsZz63lpb"
            + "obsayQUkaD5VOuvJyNumd8lbZf+gzC63PaIYQt5AQ3cjfdP8buLlKkatZsd46I7d"
            + "18jX9kvgPtaGYQTJLaauexnVm7PzyB6rPkVmrYDrTMHfBvDhfJ4KzbaOkhjdsMwp"
            + "W5J6137J/cBMlWkHceFfiPm42Wq7hn74L5alo8jIXr1FMvUl57c/6zM62ZQpatVn"
            + "a/XvGHN6W1wuRdJu7mhl3QTnxUE+M8EQOTD6Dhdc/1Xgbz7BHcfBtYbx6lfgmpS5"
            + "84kM6se/J4fEZRztW8AyandekDUkp0RoI38dbJ9qImvBNMXF16cm3BltQ+LgL+5U"
            + "XCOhFt2osmpXlgnqahb+MtPbiGsw9E9U5n1bwHAN49P0zCZbM3PeKVkeulqlWdcM"
            + "6K0R8stJGckGlOO7GLkdeASk3CcsdLIo8+EkTcBYiinjs58z4zJCBqJalbyhfJGz"
            + "n3pnP3QMfTu/kGWuzWBKTg6FyhFc/RtZiDopNUhT0NykvsI52PUG7BMon+x3luvJ"
            + "6Ec4m9CxtpFZfpJ6E5zXHV+r3/UQ6WslcmaqTDgzjgEEu5OtN56N9TIEswHW3omP"
            + "uOIYB269kU7zyDx5tsx1ojKWUzGpiepMjmnb4jrT3Ui/c+VPxty96u8HL3XLsbxT"
            + "9k/1+2Q3dsntscgzeJo68or19/+QWT/mtUS4+Af6b9KZuWwaO+NQnBmjrXnXKoAr"
            + "CX55MoLcL2daH9eIgZHjGBzC5dAeacAstAq0grtdlOa6HtvByHa9Ds8l1yGcmYks"
            + "U96tAzXpWczOJYcKFGkt6bziEBNrdxdPuvj5rahWGnUbrnLVbrwGtScu0Xocf/yU"
            + "tUDSrkw/7QvAMTY4vK/WsJy1zXisXa26JzBqqHMtwwyrKZrG0iodkxGvfZOZnxBA"
            + "wAxpFAeGLTVZGNbnSS9JuYmcSeBbTsZUYp+7HNuCztgSwqeDDx7lKhBCspUZ7XpW"
            + "jVNcmiK3uTNhe7ofl5mg+rBxEhxmCvtEKHJvAfbutfr+4kzKJiauYUe7zj5S0SBt"
            + "onywWAI/09YALi/pytqIkREtNKT9kYC3QuPo3aWic7n643sTx+a+RI/fzcrPsdYj"
            + "hHcSY2bRlfxbT/LijOCLMry2GzO41u8sGVV/JNT83M6eVewaR9NaAZjN6imcaVHv"
            + "Tc7Tm7HOeUVx7yB2TNa1CnCPqs+4ALvfcVRt3YMve8KAHSTx7LZMOPMOkBKJ+ROZ"
            + "MoZkb3tJZrMZptF1D6tsA8WNoVwiOsNHarllmSLbntHSYKChOGw/BmRPdaMEeu5I"
            + "oe2IL6L6n8mQrzLqH01Hx4rmRI0vXhhpbBg9z9Vitj0JsyXm4PHceekljXODyWWf"
            + "kyyZ+bbweBysr/Y7Cu7xfitr7vyumKiPYWIP6OruQyyrsj5l2ASQbEASpXGhNF+M"
            + "0z8JntsEJkNqhHMNutlo5gHuR8j9bDZmE5SwTnI9o6PJTVRu/bb8EaUp3WoNd2cq"
            + "aYHgfDHaCtjJ1+D42XTFUyew9Wxk7J4iHWbrneZ3tTDMY8ltAxDdINH7ItilrK+T"
            + "aNpCoMTrJ9MW62jn0kBcK3m9gb1h2qwt69tSE9EILOM71OqUZYwu5FZsHiK6jxt8"
            + "MyT53J2rNMosuzoQSKmxfGuOf67zLG2BGDwzhYBp/NgNbIxc5rLtM9WEvo7cTeQ2"
            + "MzT1wbZVm5gxUZJcNBrhVkIyZbeobyMjA22cthFszjSfRWQMhSOcS/Vnt7qJ0k27"
            + "upaUSZzMSaP0z9S/kb9zYDAKzWh5Ppus5Xheu5swipPym9Ek3GLSKqwz/HamXe8g"
            + "0hZxbTjpi1DN6FXu27IDnixVns7Wc1keO94fn7MpOoMZREJ8LYk9qx9BzgY1a/Ng"
            + "v8fLeASbnVnBkjrBb5KThadVswpuyvtgEZ2uZW7JuMpGKIBlU9fH9Sj18Xwa6DfX"
            + "rRg2+s30nZlsHfrxsBuq/wJh95N5dwIIsmQsoDPpPAfJoWUqS2Jk4ksi7gwrcoiY"
            + "5+d8ZvpZHAuEDkSbcGUVn4J+pKAl0hliT58pkGcj1b+kXmvYgCZGbo8kcu/KTdFo"
            + "TMOZ0CiYxM2VLUs+KeMMxzZBn2LMPhFoswqPegsgCeublXi9iWKJUK/BfE3mwJdE"
            + "ZtEhRvEn7FqPEiUcI3NvdXXWrznfM5DypHVWdlMvjCVyIWTXuciQykPnkWI5S32Q"
            + "JHGspS0btQESYaYEXWCcrzMQxp/q5iRrRptzI8Ks3ks6sAgxG0ZwYaYITsEzykAf"
            + "yaYBu5jIOttdZoaaRFA/BM/qwD6HnWu/rr9XtdLNYEKbYGzEOx8E42Me8na5PIH3"
            + "baAbcjE5l/1Ug7RoBD+aO78CPgM3eb0AlIOyjH+U3Exa/TQsPpBRJ7FTIj6ejflI"
            + "zItfVXnqZcXoL0haoF7U4mJaB7MJZycnmxZkPr8jt9Mr2dOH/rUHoGXjcrbH/lGH"
            + "0uV3uLYRxxp/mb3HZPP66wsVdyXK14J4RV3SL+4Egw8DV8N32E7eCP6t+hZretTq"
            + "F4ZjQFRe2arYNEuxgI+PZQF4/CAbjZMpBMRSgKzSsR6IS4E1hgFbGDiQ/PkMmQyU"
            + "dUBYpm2cWK+EQZbYGZS1AOa+2Lcd02wdz55XHoUs1JRBupn8zGRYW4nagGq0fMha"
            + "6TiHMoJyV9iG6EhA+MmYyVK+GOGNu9K5+45nPiFq/ptaw16iCcV2zveTbMmuPDXp"
            + "Xqt3VDM/zdbSSuo85g3yK0D0HCawOrISdzYSiF5NxdWZme/7XjXYx6j31T9wt2qU"
            + "jpS0eb3Qh9BZ3As+12HqS2I2AFkbssPIJDHWHdXh9CNfyu0hXQyojLBV8xVP5anA"
            + "4DwSGvdF9wnZuW+TaI8Gu5nPKR66gUcrTZgD5H7mpdzxTGV7crDdHi37xQ1ycrnc"
            + "uupeHHOyBmdJf+JWlaYTjJ6z7WOGu1iSrf5j4FltHnkmL3SWAXG+AbMtW90rM5LH"
            + "GvSjja2sD8nHFvauyFih98FO3IfPVZkxp+rsvQtCBEuoCx6TflItHrkx7H+QLU42"
            + "IKuAlCn41UMxAWgN9PsCJcvfZMk1i/71PMpGeSvjNnTDQ2O/DjY3Y2hqpmmc3wkY"
            + "Bztbubv2y4J9uodGuUUZ9g5DL7m/CnsWiRVseQo443oQSfU6cRspPWhPHgyFYzOS"
            + "3KOeRp6IZWeee7KZmjIt5LaiyfUUZ3c/Av6IAXt7f+2jnO2k5pXT2E+gxT9AiFZw"
            + "Zoi2FsR99zBdCns72ie3QqFZ40LxH9vLOO4qw3l/IxumD9I5hxX3XwCOx13M4GJx"
            + "q9VMsrSjEPdkNhc38m7eiabXrOHzudcEsWx+8uTCOt2QBSR3i1NImGgE/Eo4xi8g"
            + "Mjv/7YjvGo7iXFIOZABro7sP+O/7nDkJcRbuF0+m7ce/7ePytb9EtJqAKdCbpiGr"
            + "eDMtoyK5N/WPDyV1sYsM6b5+D5eemrJKZT8vxxaqjoH8xFA5N0qQDKr3loVPmW0G"
            + "F9Mf77KzAFYWniy2JOS219G9Wt0HsWG+cys5XSCkZzgVycs8GEkEBSCz62xuZtxM"
            + "Qzlfd0Zd7M2KdwqFTM5qNYNxvZ1ZdfKoZHyM8Zuc2L+8YjvAeBDcxHKA2OVBTIvO"
            + "pFs/6uPsNclSvyw6rxI32dXMRB5Xdlu5lZlIdHZa2TVlodadAb7G71bNqwmfwOFN"
            + "snyAmGVj+eSL+DMBDWlKml+fO6TZApzHepPQLJKF8yRBnsCtE8+NdoJXypqsM89m"
            + "LrlYKtkk1I/hLT2ThTGbQCKmGOdDVedg7UPcVFS5L8+t/gx9mcKaiMwubCFTtlOT"
            + "JW8EsFYLXGDfDO7evEnkWuEdbCepLyN3KVVX54ZEopQHjMzNUj4LCqNOk/+nyoQh"
            + "GrY0EiTF8tBwCGAv/y5moG9k+gPannwG0VXvrDWsekHljucVg9kwT1em3eHYJ9I9"
            + "ycwSnRP0jdY21lyW9M8jEyZm+JdpduHVBLySnWkm/4EfEwCeDcg0ubajnA5qU/k/"
            + "Gi7Lzybjq24m+H+Rcffi6eAV5IvIv8f1xMzbrZQ+8dnqBmqN62zqWhmzknEL1ZcQ"
            + "tIrTZC1zOQFJ9t554Rws5wZz9q/wG1vnSYkWmD1wLcIRWblyyzCHJwD8ThXGNvb0"
            + "RofsuvtQNB9p9qSy7Wi5mNV9FWHbsOT2fpXrPCSZd5CgU5yb0Sy+wwVvbleMxCe5"
            + "MzyfJeCe3GmNPbiKcHYnj7BqQkbXI6JSnqnIsjzu+zU4JkqFrRB4KrNFHjglFfcX"
            + "mg5CrWk3GGsZzMPusEAwj9OqeUmQ+41vmOxlZub3NQhPsMFl1Doe5SnLirdI+9XI"
            + "8phgrP45DAL2CkIGGTCzCVyELrfvqNr5Ji55EbFMjpcbv8yg685gMe5r/lVyZ9c0"
            + "Gu9MMu73e1EczsP0SYxs+rA5QIemGWRv34XQSnZmvMybg1mQm7z89qJ5Z9ZIsIEA"
            + "+YWYbOf8C7kZyUOBSayWLz+XT3OkQ+4X5xCxUu4/fZzhKAcuo2EAmyVi0DkcHCgg"
            + "05DsneYc7bylo+zes5ZHNy3QHs3B2y9DNztZMgrBVNYNx58heDp3ECx2QjUP3eJy"
            + "7g+GBBjAj2F/5pLs9Zpxtmu/OHfJg4yaPNhozm5xLnPHaWhBNf1CvZmSc0OTyXHL"
            + "J6UTtol8HyH3Bl6gnQGXh3DgXi6yz3gpd9pDT9R8s0q/RxV3rVSMOMSA6VDuiWah"
            + "78v7gDN0rL7+fbXklZfGAV+G2A+tmLnvy+3qaKgONS1lp7FS3qw7i0RwLvsFgn5c"
            + "yTx/c26B1jaKE+DHJmh3BqxteCY6M9Ut48ISWA2VALkvzRS/+ouVi7l3Wy9cCesg"
            + "Vh0vDgbfmA7evjHh+V/gHyEK653NmQLm/CN4zUcrMN2elW8ICTd9jzRS+2AdB6Ds"
            + "Y88WrF0xE7qW8LZj8Bohz+UOaus5XIf29dnMjYm/1yx8k+xXuVfIRmYauM/ZP3uF"
            + "gdmy/ToiV1Az4WsyOUjPiJuvnQambAavChZrE8nnMnXOYu5KgZ/NuFkfR8z9PBZe"
            + "DMZx2jehGeu6N3ibhHwzZWMMiyZ9SfZmI2oIQAfIj+cjMHcD63m3yhksl+psg2tT"
            + "JwaYSe5tQ9Qnlj7TR7GMcwEmD5AXgnw8soVQyCuHAXTMZ9+KjmzcxVQj5uXRCERb"
            + "8K7dxWsrNj94LFVsmd8oytfrmPVdyZGsyc5kkbQbaBDPEKXtMM4NwnoB7nuGwcGT"
            + "fgweZ4Av0D5DSF7IDDWKOf24u/UAGcC8lg7m80yIzSTkCWVvbi3l4hwSDO6RurLe"
            + "dy83LINdbdMxi99jpF8WliRKdiIZgJlt82Yz5hkh2/id1YucJVzOUFgkuDF4qOt5"
            + "jL0r9zJjSZ9xuLz9PN/h0ywm7afCkNUZ29ckvlccaao7iFAMrVnAZjDgtfP5fqZM"
            + "zby/mE/XAGQg858/m85/lZcZPQnKzZ3NQi5mC9XN4zW0QqK/GWYEeNrY3Tu5fVEX"
            + "Jv3IXJWb2TF7mrBmUpdpeCSXAT4SqFOzRt/yS8U0YLVzMBPyBtfdxNzPEUIL2yWk"
            + "BtLssHL/FMQGfsJJVCCfgHsRezd/FIIQyxQ96q8Ngmwrk01ZQdv39kY2qX11I+Ea"
            + "Eo1M1KNxTYLmyK/zHOet0Xz5t4jfAyd1S7L4zkY9SZoPu0hlLTwDX96GN2mc/zn5"
            + "2N0OmrjZJ8hPBm9Uvyfr3+3Z4849D+jMzFPgoZmqyy64SUwWyOUefODnOt6vITJD"
            + "phk+zdRM6UD8PqzryEd9GTGjqXzonHL/WT5Q2xJ8eZG3r9kP/Ub4B5EnwRtYJY1H"
            + "48xMya7cYyf15iCYwIdWXbmZzZ1iSPLkILu4niLxKYmxM7+R3aR5PHNzH//MIWw7"
            + "TizEIaur0aa3HwGZIy+8FffaID1AfJLZS7mYh51535MnleucXByiOatl7nX7suhn"
            + "QnhVIpOPBNbjbQfYcESTKVhPd+9GJku/YJTxF69GyYNsxe5fRtGi3rgvv0nRonk/"
            + "aPFghhDmFUQefy5AecOBUDWc+5xowmjGlWeSD5/MtDEurv6C1k8KbR9SrjrTjioj"
            + "t1+kP9qkeOAMthiOLYydJWvy3n+k8bGIrdk8XpTvA9oBNCAwXPq0YmrewdyxTfE8"
            + "gzPaVi1ykefNz56th7Yxd2l4+CbF2Kx/T51bpeldGUqDjxW0PIHpZ2Xrn1y8/ofm"
            + "nH1/G497NDyYDf+oXysu5/dq5r2YFX6h/Hn6m/B5u7EwA3duGFZlO/2rPCcYBcq+"
            + "hnjvPB96jCVZZLIevPQDwQkY/YHxoqC9chi4RGkA2zNlLTGWJhgdN09HtLG7PbJz"
            + "TCfEOvPUY8pnSZC1eXJwjiDStlYobhO0XwnkUxGePWDuQqbkUdJ18TSvFaf5zaZ0"
            + "G84n+Lkqo3ED3LZ/w8ybMTv6M3hkRZt6RkkLGeMNwOdExMeTeUK66tMGjebfZPVb"
            + "LiqTOc6AhpWysDXXnNkkkpfmPePKFENYfz0wftHITNjmQ84mYL74iM487WvDupaa"
            + "vDbaLJ3WYpiknvvb7NJGGjuLdgdglpW+HaDP0Qnd2KtzohjmEczDkxm0bhyK14jM"
            + "K6dRWl8j5q6DjOG9YBAgXupS9mDP5NXY+kw4t6S2kuEzzjFx7cLMn2mdnVzJhmHt"
            + "KVScJUM+4sbnaj15yzp0ht6Wz8uJPIFYzZqFTO2rLmWXCdJC0VggutnEbBcMCbJJ"
            + "6iQ3cxeQTxdWAHOZSGwV+N6icv/BAODL9AsRLckOONuBpzM6Mhf2EfZN2PLKcC3w"
            + "ckd3SdA9HBQI8xi/H2eDZTsVk/SfVB6qLGBeP/Dn2d7Cne0T/c4jJc9S1zIgj/Sy"
            + "sx/AyJEi2+Tsp30Wo3JXf90dtKzoZembpLKgK4eBOxlieXAxo0M1WJobDYQVF8jX"
            + "DMnsJu9Ivo+9VDE3Q+yyDI71CcH4t9qAE3H7xS6yj5lxtJwCT/vX5H0Wwpcl2Wod"
            + "beG+wbS78khJ2O6iTZqsMrjydCivzWdjGwDg3uBZwamk5i+mIszNe/sXWSKdmzuy"
            + "9aBa/duiTfIY+nt/3bi8loplhOUGPk/aNkrlseeVr34Xf1z/A+QsOkBqxZO8UhhE"
            + "UF5FbAZXbsHv280UJBhJvQQnNz993lFrAHzeUOTLjNwTrYb6Ujoy3rJG5A6lH/Ls"
            + "FkdiXdxY1uNbRqhvhcFmHm+wCPQlbjBV2xjzYAbLWON+wp0qTxxRpcfl2XrOhuWm"
            + "vVlD5CCimw6ljjsjrVvb9V9/rmAY2fncZd7u3DH2pwzUsSTjaVgGfjYXG515ptBK"
            + "RL62WG7AP3YCB2Nm5sYf+/kW9myHJ8Hy0vtV8jQnW6qhsmUeHyVR1rRNXLrjDPVs"
            + "qIYfxHQSH8I9kjH94/QAFk44v4pGueHrPRTpch5e1UmwJ7qIkG2nka8he72x4snP"
            + "LKHXZA0ZwqHZxmULjJe3ar3uOq2b5quNOxhkz6vkseB4RjXtyjNjZQMbb4DxvZnF"
            + "15k/mrib+W6+LMqGPPu3pZDrn8ElS/LqrQ8nM1bzmCnZm5eqer9f7aGmSrF2EvJG"
            + "a7PmsX9lKAyRmFS16MvTwo0u10qvCWiyzs8Gx0QujXZG6my/0wyn5X5zo5z1OX5O"
            + "z94uYcq4Lws8X7Oq5m49n1DoXugyX4BldoknTeT95njzX8br4HfBkLKWXcQB/RmC"
            + "zOt1mm/oh3h4HiHdnK3BRcSUx3d/C9luxDB3bRfkNOYbsey+7s1SO/Nb5nE6+oNz"
            + "uInleQQtn6LvVGMvi8wCy07D9EOwfpXhGcOLpOhT+ewmE+JKIVkLg3xRd/83DA/h"
            + "uKQr5blXuuxMvi1WeSzujH9Y8Uwi8RzD86hjAWBaJfMaDvfmyORk563ZnPTOPDU2"
            + "s+fz2QxP/TJLZUs2qIuPsQrM0bPe0Jga6Te8pJgr/R7+FxuPBCN7iht4MNDAe6Uz"
            + "6yT0kyVJ+ut5+SD+AeOyK1wM5vT2E+HKni3QGv5TWSdot8TaYYbNg35/1YFekK5W"
            + "H9PTeTCUTpPIYJ22u8dWeY639mR7M6F4/gckfbOaAelvPx2txL7oGcxLeDmHYa/m"
            + "DiNvTrccxFm9+dQjK8cCWpqkw4NR287V1txpPJqJdNgBYiYIA7JNuPtFLZPY2fcs"
            + "+B2oIVP1IpPLhO/KnJOtlvlg8h6iJolXPpWZyeAtQtvCgYcXoN56inEdDNr2NObh"
            + "l7lrII4p4jF4Z9oyPW3WsQAOV8YiR6voTu5kVEw9EhfKK9ZpveMDWvkzYyfTISjz"
            + "IrFFomXnMvfN1Uhba/SNUR/xITnnNy/v2bgJ2yzp08y/vuprNGdGy9AfRexzloPn"
            + "s4O6WiTDf5V82/yChna2jtk545+YUVx7QPZG43aa5xr/cMncnTcSKwGbqSpGZL2d"
            + "iWS8aA2kbSq2dvLyHC3Zt4Hc2WiWoJmKrwXOebY8LLHIJyhzGmsNeZnWSnjLIWVx"
            + "frkXD74IS/NTcunG3M4MF4uhYLoU7e3Ztg44SMII8wrJ/ELeemSZn7qrDN1X9Jgx"
            + "9xiqEW4StFcT0oUQmdiBLXsAlZiZQrxVe176rvhSeQm3DAQTycmq8vgTii1fIVjE"
            + "+3ayuvTREMNuT+pvOJu6cMr00X7zEUS+Dlj3LezncmgwolvvCgY9ZQ48JoX/lqcU"
            + "R1Qz2guAWAa4vPVeRkHuwzfTPo/IeQGX2DyqzIo+CLjzOlSRzjy7ELD51OmVq2ho"
            + "z7LwQNb3PG/czuZ8C9jMmjy/bwNI0z4mTn5kah+k7bXxiO/8Dsy/zmPpsuocO888"
            + "WcusmmUtU26+MRjchYE4Jh5u/sM9iaFzPgcRBlxQnpuO+CgTUb7cim0k5KefLl5E"
            + "LfgRESaEFxKvJsY2M3wca3K32iYK7do255vP7eBpo2gwrx95FfWKJNjtc9Ta6dzI"
            + "0BUyoe8uQnmFnqgczIDvkydLMtS7MdHIzyOTcUDIa48s2eOBkCDn0V+CePdrLham"
            + "99rsOwZahBYdSlUHI7lNwyyWLHhM5bKfEJKt2Ctd3TX1VhlFxNjsLH5+J3a/G/Jl"
            + "wv09mcyUn2t4SJJuE7zJArqtsXbcFZnkXz64vBjqXB6DizgX2ehAxKejSn1hnlrc"
            + "nWJQJvhLM32/dlDZN9DhQMnUipGruhmqUU5XkiHCPl0djWTdXytf/qCQPGaQE0qH"
            + "ZGOqzR5k1LuXP4TgHwwTn0vEB9wdyvdcrsUSuZKpbDi72LBreVQM8c+DTNinOI8u"
            + "7y5wfKN8L9WjvDT6cbn732LifsKJQXgYx2KRlp8is3d5dca2N0sCdlBiUHKFQt1M"
            + "VNLPKAdO7aQgU+GkA5zI9ipvyqGr5S2FgCaeYwfbxNz/XJsCp259DVpFapiT04Ro"
            + "qA4kWNSpI9mlgxxuqihpcemoJLlsywr3WApfrUNBE9wqy1TYwT7tGHRp71IAqqR3"
            + "LB5qMfJZo4QNNWKCQOWg8ukPOZM20eB4KSsWW+Ak01E7sKEmnZqBGXxXp+hUHNGk"
            + "bqng1Op+eB9NoVXJmMpaMir/XfJNu94niF3jZPhzYBqERxxQZMGZXoVEuVvRX7Gw"
            + "kxx1+kZdT8bAb5tZMkHPOIywPWzCflggIQUJo39UbJFWaLgki+m3l7BgnWKTScQn"
            + "C4DfLIEjmdM9SqIQITlEi/EqIT2kgGueILhbMfzzUovdXcvn+nsXRPcrqqk7sjgj"
            + "5UyNmNmzJ5jVcPcsKj5THqujaCz2mfgk8lHF6E+4hxCefOzQufxJDy3kM1DoTi0y"
            + "eHxwGWanlUTXu08xi4PGZCYVY/GAolX9s4U6ky8ER50rTk5Vieju6Yzi+FnlhoNK"
            + "Psir9xV3IcWqLiXriNYLE73wwS5wGpnFPpdiCQtR4yNVaBwqVS8ylyRciy2PCGmo"
            + "XCcerDrFiCNB6Z9q9S8XsxE5wNepQEmIQ51MlpAGa758q9AcURqZEU+TIYkbhA+1"
            + "kBL3hHP3ArConlmCr0Jpr/wVVLwRah5UgunhEwGUmxE5Cgn480+jLpodzK4w0D4U"
            + "4Bc6+V/1VOaOzzbjlcz4JDCZUiW3lEhJyA0MO2Q48F/bzaKCeIPE1eiqR0nZa7Xl"
            + "GTfRuXMTBQlNK+way7c8xxY3qnRXZ9ZJhZetlQ/UH1ZEEQtAjDwnDjuBRNGeZ3BT"
            + "nB8sAtiGGx+StxRTkbNcneVk6FWOZuQ1TsnkqmcZTsSh0q8iz/SqqziwQoZsJdQ7"
            + "li6Cqxa2otQFbI3c0F6ViJl2B9w2O1Hli97xTlo7FTqVFyCTx6nYGa6iFNJ3Fnzp"
            + "0s4YoswEefV2j7N78YrAZvL/uRgpFwjDaFnQ6DizSGM/XgwVAI3lkjUHFkWQJUX5"
            + "j+VJEcu5AwdmkKCihQEVb5dCqZ0KoO5b/EWvhQqqJYQKAFlCrCF9fKEhpylvGV/J"
            + "TpgpDhU6wJQ3ZsQTAwfcOlwSqVQniQmE6SKmMk0L5uzcHBk4rrR1Kv3UswM3Wnwm"
            + "qh6llzCXNEoV9HpV8FYWQwRXNaAEQDvKKorQ2bsMSkNztxKYXa2ZGH5NJNkX1Bou"
            + "Q2/Q7VWmtZ7lkxbedCkQ4zq6wG2aPLI4amrdfUdiobF96F4mvKOK3p3LtphtSev7"
            + "nF2LPCW7aFR2Li/Ns9f9aiGWGdy8hEkjKj86lKzONs7M9JEyx+LkoAmS7yqfrdW/"
            + "VPyVjbrOK/bvUQxgf7UZMDNDAHEVgRMKaBShdzSWLtYAjbXMplsdIr0KqvQeWmZ0"
            + "GokSETCKJ9Uo2SY5vln80cgwAleeb/vg3KsI6FQUAlJIKw4BrGJIvwCSwcB3Vesa"
            + "IUzVWhGh+HBBW/qyX8oqUYsgexjDR3VkGH9SpRELMvfRCAmdJ9Xq37WTJ3OYUwM3"
            + "GFLJOqY4EHpLIxnnlDWXbHFW5iZk5zJg8lFyPrEfqAWrWVA+nFX+AEQiUdalHHko"
            + "giprgX6BJWT/Mutzq1dZSHNLAr1vFL+gw7VFWPrzmOn05s1rEKnVv+KmUNfN/PPT"
            + "sQBzUJkTCGCFlMEFdSo4K7ZCN/f7drJOTM9weL1TZH9cnoyS4iCcWYbMvkWi3D5g"
            + "RxhYiY9QNijHHegLBacgaKBRELGqdy6V9xXygVkhnhymqHRR54CmvFJW6kimmlPk"
            + "c7mPjoeYYIYkdoPaq/RVju5ZnmAJbRVyzhGNEwuC95QKizoVAuZQ49itXPYq8ijA"
            + "nm045fABF9OQ3k3AIidRBJJPabdSR+jQNWY2bVemaCzKuEylS1MIUgxsrhw/tMTr"
            + "vDLx7lwGDTKgsuZT5bH8d8rfciu/W1Lr5PLYWbIgoxtIZxUkIdDdvlvTq1iPKJNu"
            + "15If+2R9bFiAPu/Fji+KOfruMhdJZI7JmApbsOVPtp6xWOROrY9z9zJck40XYTeW"
            + "8/rif5ehcqIbYO0YQnx0rf7TAgNQeTJH0xdLlltSmNnk2lChCgj8BQLlldrb9K0l"
            + "VnSLtclKKXVUIeHf+UXjfmU0nFLSDkOvQjNIjbU9yk0amR2LxYL3APjmOllzcPFW"
            + "fSAd050swCMGkpYSkdi7zDVI8qXp9U6dwg+b3KqvcJ5cFsavFh7YrSLmDicfTimz"
            + "60I0P6zcRCqC7ynomxOQGFl5wC1FmUMLufks8AO2vOe61wYnkQiMPdGj+7QyMj9c"
            + "ontSyfbGYueYc5A7uxXYpybFbkixV2HPS5d7nW2ZdB5MwU0p+64dU7SKaHEPEeN1"
            + "KbWgBML7i4VCov31LmmuFwsy2YVMyVoh/VDpUv/rWsOovAR5NllGCqGVSpdiVyGB"
            + "jtV6sckCiH+6AKNFGIT+zDIVAgxaeuUQegsDC7DwpHsZoXoby633ynM8T3KKU8eC"
            + "2+fKTpCkg8p0mg057EgAKxWfL1wMGwXjO53rEEgq/DerkYHInAr1w0riskA3fdLx"
            + "7CKVrR8pww0YF1Tj419Lwk0mYJdCIoGTk5qz25UvJPYqGOxWnkHk7uge577V4Dmi"
            + "OHpKKStlf18U0N2jAJlHa13K9PwFCQ3ZE+0iheMuySQG76isuBoVgy7yk5XogTf1"
            + "edPL5a8rv17yLa8fJRu1oqu/Q62+q1VCa+5DOxe4vljmF2CfIsXQZC//D4VHGxIx"
            + "kLlwgKb0MVUAQd6xg+fHlxwhVxcuGKrvX5Q9QMUSJ8SB31g6GQNskIufdEeY+SHT"
            + "CJ8QOpjBxo61BpEXxoqDsqwUNJxRxrU+8ZGUIOrpGZ2+55yUdCr2HV1W5beVxJGG"
            + "4vf2orbSwkoWkQlFdX4i4Cd6QrgHZ4CxXZcSmS4EIkUnAmQacamTqZdPHGIAFnhX"
            + "ZB8rdRJktMaHEtRBeaQlszCwiR2Q47Y6p+CKB8PgZPGFKTiE9d3lqEzWONK5e0km"
            + "MaD90GIwePqhzVS3FIEdRfb13y+s+xbEDiyKxNAlf2hniZIPNGihjec9i1By781C"
            + "uIpMXlW4aFTRQglGKnApQeZSqU4UAuiogIlHKsQyXy/Hmb5bmY45/rpk9Lgq93nV"
            + "pRDDFD0hyCqx8sdYRGbAaCGBPcay2JCvhRnQ185Zf26lkc0dSqPVsgoGO6FNBXoq"
            + "NDo0EqudJQDRwh40WqpsYEZFWcmsAHm9VGEkXcrKWmQVCyF6HRU7pVSQSTJFiCsh"
            + "Ks0ms19/dgeoBBy6Izu4hbtyVOWjJVZV9oo7j/cugPG7847cRsOD1/FjC4F4NVLr"
            + "Ehed/CacRaQBQHs+Qc2uMp933486j/A/WSSZBFgH+q7lkjkc7lHsUuGSYYlBJe2S"
            + "hz1SrGeZCTsVLVWCqKswVZSM0CqSiDEfXpjZg4aF8zOh3p0CSqSyr/KfDx1LCysY"
            + "eugONr38QZ/H063Oyk1xxrFbsb5bkYFqXXYyj6dgMvm0VqjtVExhgXzbs9ZAqXZk"
            + "TOx3jIfZR++IM806mV3ZhY8YSpXku2SjIYJPtI/b8U8C8aNrQQbmAneURZTw4Jy5"
            + "vI+TuSeVGY9eCDKPUFLoO6FUSN95h7VGhEvRPbU8MDqtzNZ8oX6fYgFlnD+itFiZ"
            + "yN/svMuJT8/ni8FiIcAfL3ayHzdoYWUS5gVDRKqxKK+GoKhh54uE0KvOTB7xd7dS"
            + "x66FTF3Moc7BTPVKPl6XXcq0JEwwnPzPbreclHPVgfCDEgl6gIIKmecXyk+XPrrI"
            + "ZxVstRjivUoLUcYSM6CIgNNnFsCk7wHFI3I45dALyLHgzXsM8kj6YtmskAoyNjLf"
            + "BL1/AaBD0aBxrxJ2SJBHgMxnbdfSC8ivFxbGc+sDtQaRgxbJtHFCXQt1eEmASqdS"
            + "an9C62Jnaw+3Rs4q8uDg0ZsLLjpp4ilb1adV1zBlpnp1qaScYGXVTrZGIhqLUdpB"
            + "zw80Sr0sVddIpZygEiOYdNG3kWuPOSvBVTQZgBVhFbt5p3qx56QDp4PJyPWjcolb"
            + "GGWKkgK95FYC1CuReNWxsK/qVTKrS/GYkE5WuJkapqU44bf4hvoTO2brM8pshe2o"
            + "ko0iR9l+cqi3oFzqBF3nYmU2gG1OPkttpkpe5jEJt0gp5QsINCK7xHlm0cIORHAi"
            + "vHIAKbHoWOKAGWIzc8dCQHRlegUH96oKLvXq4HanohKqkkMpwwghvwrU28oTAmS4"
            + "sBsk2fS5dqGsDMdjuO5X0ursQgrsvyuTNGJG5GukfAjDWljvU1L8ayU1TwQqGsdn"
            + "igQVMmVr14KBBCdq16Iut0ady3IBHOZT+StNy5zoNZgRzqsmM8YeXSaVA6pNnJ+v"
            + "lKF6QrFaOM6o9irnFHlfLpDtuyNC95KYqWokW68iao16nk139N7a5S2aOUd9NpI/"
            + "LQNeHnyhZEDQkZiJWr63zXci2VGBynT3/cK1cxmBIm0Qwvlj5c6rN+KDi8s9i7O7"
            + "FR2IMO9p/vejg+P/IKe424cRz+Ghi6e9yoZZauiRPD8oCxrc80VyvAHbISUQXAAR"
            + "xVpgC2QWyBuHZNy/jFNixImH1YgRVpddSlyk6vN5ib49hbGDjQE9ihNcZM/nSnlU"
            + "sYQOcFGzlyeL0ul555GFA+tOtYZKBU95Bk20FO20Q526nBb6xjKosFQt5GnnQja1"
            + "DsKPKcyHlQijZsnuZZSAFgj5TDkg0P7pknM8kioU6R8ArkedpHQokUQI5TNLv0hJ"
            + "GEjTRjk5APthuf0BG0rjRUmMS/LQ8+a9haXSrZ2xWuBH/4HlNg1q36kyChGQDDwm"
            + "MRmdko4PFrQZKV60IiNFRYkS2duLQUADPxoSWan9pB2Bphg9rcwSWSrAy7hvVgP4"
            + "tw+bKiaGIXeghVdVR06eupJ4NGBF4HCpREDD3jsqDIEGAwWqUzFQ+ny09KJvLO2I"
            + "2VKF+syCKvTkeM8in8BeJW/MYCwlHCXt3UspKN2KHNKsbeyhDuO3iorOZSrWeErx"
            + "lQHfLTeQcOIRIVo2fMJMvFfxyVWVliURE0MAkcdddcbS7HKnHQCoCAkD+cculw6V"
            + "2U7yKxj1oXCQghkgFQ+D0UBDe8UGyT1LJF/KYjA6T7yY3qlkHolswdOxYNGzWAQ1"
            + "FTR6OaMkyyUyugndBrmXnLnbG+hkxRg/FFVWGbjdyuBjhqNzCYcK8MUI4AcUqdxG"
            + "DyOWU6LX0FCRiciYYMiyDk0X0xAD6KHdteHRuEPot8skg6d7UQYI1jKFqWyChZIX"
            + "leW6MHJQKCK3DAHwISPZIfm5ySZcDO1UjGOEdgYgE2PSUPLHQJVk2CtkuIFGO/9V"
            + "HNoRW9XYwzHHd3a4wE7uIOhZjKmImZdnF/k6p7GkhUrXYinZu5ZGrkvO/QpEbOTE"
            + "hX4y66OtjiwH5xeybkUJ5bSx3bGGoGed/KmgRatTiYrbSJhF6nGlcvsMPeNSHF54"
            + "dCOCJb9JQQrIiqGSUvVaGA4srhNEDZpKQQUDp7FUUQKPOlC7lwTkwBFlWu9cUujj"
            + "Bc48sCFx52LXvmXxSdMtTjaQkycnRFQYBo7sePYodp5WnnntXj2T2kMaqdIJRWXX"
            + "Yh2jKGfpfiX1jJUp2IWRMQbxoWWlUm8sGuQkEdxXIQXPOUU5FvlCCrmHFfABImR7"
            + "FUzxylD6WMtfwll+IWjyj2JUbcz4Qlnd9EsvGOdfENLngih1h9t9IQAgdRgMExWk"
            + "yAi8Ke8ZRqSogsEUdWxIUTAORBcUg7RwqVOhpIBBx5atEuKKhRoSq8CIH0Zd6FUI"
            + "x0srgRodLjuXrqrxN/vYDAjUKeUBcq8dSYKQJA5TiJAGFS1scTCWPJLUK6mUo6FT"
            + "++uqbskH85NToAMEIw1n3skQ9cpNveoOahgs2bUAiz6ilY3lmGsAT3fe+H0jyMnz"
            + "vQvDsSV0OLvsMI11MJLUsVEakUcMhnOLTlJpNu61aO9Z9HTbwawXWyUCI8OrBNDO"
            + "KC16eaqxwgeBRu5jya7PRTXJqNBBOlLMoOT1foWAVr0YWK1EZj79QrGvY4GimpQA"
            + "Yi+EsWtJX41EgRG7gy5ukKySvaUmILKOmVoddFThr/QpK7dUWE23Ej0/aEVPXEX5"
            + "OjsJDjRKXcgoqkJVtUCCSweU8cQ+ErQzsSpROtjQoYBCO8m6GoscdaMQWHlufbmz"
            + "Og4tFfMmPohBFqG6Aax+VHnQ6xIxD/gKnN3LtqAa4XxiVIVBPmdlEvv3Kgw2eeLM"
            + "kV4FyiTmMCdUKbX/IfCEkof4ONEgdzoXgwndpUjgAlFUig0hPyzoyTQGUaQXRKQw"
            + "VMlu7ms0/WDRSM3OxT5d4Nq/CGdPlgRWVgfzqzDQqsI6Upijl1umJo3DjIRlTnI4"
            + "4NAZi4uR+hmjfFetQaWiUb5OzFos1+djhZkpyK+SoFKEjiJ6K9FEqCj5LFrykbID"
            + "ihsqv8y3yfnkemzm+Wf+SSibVbZesNN9b8o/pzq2syfiu/m+DNlj+xq/eRi8Js+V"
            + "rtSTf4OyNd9OvPozxbPUTu/h5h4tUtI5cU7B6UclAUwOUDzPizrUnyljhiFHlLT4"
            + "Bl1aZzs/Vd2Z7V1Iu5f3AkdWL954rpXsQ4v9ApCH10iIOZop+Vevns7318KkKV81"
            + "5H3duCoI2T/tVyAe5IvnBh1PX4yWd0nhvHGpYiBwfVx0cQfLgTi86nSviZxIT0OJ"
            + "U+38cnGsPdpGkF+bP5pjQ54t6pcwY8juVG5IR2s73M2VH87CLJCZSkPLb5YeVgbL"
            + "Yte5P82fyeQfp12m/uMyt/fWssYJc6SnFgCMvt9aKqko35h/C+HOFEhkYccSb1ay"
            + "dWr+3ZSL71NkT5q/mrnBGS8z9wxV73evzkfnKJanePluRR5lBmAyDinblPdXn73r"
            + "WiOblugSgqPKDXlsVcub3T2Lt13K7ClwQi5u/JBlZxUXQjSYgONq5XM9aUFidx8z"
            + "ksH2+X5MIC1+9ihgjrxB/015pUrK2qwJH/K9se4112i7c4Qi94zSX7ujQ7lFkAOn"
            + "lCzUBfMzd1g11/VKZ76Ul01KUPOs9TLV6/Oo+tY8O12TvyQ7rqQBV/JHN4sv0ufX"
            + "0b+P6sAUv7lQkb+CQ9SWv375ZYq8id7+isrNLyoSAMI+XkbDFrX85Vx2PlufUZm+"
            + "UjHH1f5VEp5QjYS8h8o3Wj4s6+jZcv5i+Ml8Grw6hfZf5G+kwzqDcuMhq9fxJfG6"
            + "C8OdOh6bmV7NcrSVj28pu/6gu2KynptuVUxIQdqr+Zf31usadKPK9WMVtMYNjJLp"
            + "o4XKOqeFfAEV1pNKBhpcSAFoBhd6NvQm58RCmilcnrJQuk+6ltQbUiA2qWa8Y/5S"
            + "vkzXeGWKzxUbbWoSIVvCzEo9yrwvVGYOUBqTQxg15Ark6R6Wv6FgQf7EyAB2sI5G"
            + "B4/zF0rm6uZ80YTgkia/zSmu6aNYrSnZT+ZkP8QKQo8iIdPgag0mzKYX9d20QeHc"
            + "6e78bxvqf+hY8gpptE5H9taGl+sX/eQP0/4hGf/ftGeWfOP4r0ag2vX+V2v9k0X6"
            + "jaT5S4yZN5Lmv+2A+UukSzXa30iaN5Lmj0bgjaT5oyH7k62tf7mp4j/pwhtJ80bS"
            + "/NEIvJE0fzRk/8lh+j+A/Y2keSNp/mgE3kiaPxqy/wFTxX/ShTeS5o2k+aMRkDQP"
            + "DvOI+N9g9OD73+jd+H8/YPaw/heE3eahtafq+dh+wgt4/3Lv7RqqB/Xd/1zv7YLM"
            + "G+/t/izv7WSm15R/vhd35eXcX+y9XZ5K/5e+t8tLqTfe2/0Z39vJ13//i7v/Aw=="
;
    }
}
