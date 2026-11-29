// ---------------------------------------------------------------------------
//  DocumentJson - 補助ツールが返す JSON の組み立て
//
//  tau の read_document と、スタンドアロンの pdf2text / word2text /
//  excel2text が同じ形の JSON を返すようにするための共通処理。
//  ここだけを各 exe が共有する(Reader 本体は tau だけが持つ)。
// ---------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.Text;

namespace Tau
{
    static class DocumentJson
    {
        // 結果の入れ物。
        public class Result
        {
            public string Text;      // 取り出した本文(失敗時は null)
            public string Error;     // 失敗した理由
            public string Describe;  // 構造の説明(切り分け用)
            public int Pages;        // PDF のページ数(分からなければ 0)

            // 音声(audio2text)
            public double DurationSeconds;   // 長さ(分からなければ 0)
            public string Language;          // 判定された言語
            public List<Segment> Segments;   // 時刻付きの区間(あれば)
        }

        // 音声の 1 区間(字幕のもとになる)。
        public class Segment
        {
            public double Start;     // 開始(秒)
            public double End;       // 終了(秒)
            public string Text;
        }

        // tau の補助ツールが返していた JSON と同じ形にする。
        // スタンドアロンの exe と tau の両方がこれを使う。
        public static string ToJson(string kind, Result r, int maxRows)
        {
            StringBuilder sb = new();
            sb.Append("{\"ok\":").Append(r.Text != null ? "true" : "false");

            if (kind == "pdf") sb.Append(",\"pages\":").Append(r.Pages);

            if (kind == "audio")
            {
                if (r.DurationSeconds > 0)
                    sb.Append(",\"duration\":").Append(Number(r.DurationSeconds));
                if (!string.IsNullOrEmpty(r.Language))
                    sb.Append(",\"language\":").Append(JsonString(r.Language));
            }

            if (r.Text != null)
            {
                sb.Append(",\"length\":").Append(r.Text.Length);
                if (kind == "excel" && maxRows > 0) sb.Append(",\"maxRows\":").Append(maxRows);
                sb.Append(",\"text\":").Append(JsonString(r.Text));

                if (kind == "audio" && r.Segments != null && r.Segments.Count > 0)
                {
                    sb.Append(",\"segments\":[");
                    for (int i = 0; i < r.Segments.Count; i++)
                    {
                        Segment g = r.Segments[i];
                        if (i > 0) sb.Append(',');
                        sb.Append("{\"start\":").Append(Number(g.Start));
                        sb.Append(",\"end\":").Append(Number(g.End));
                        sb.Append(",\"text\":").Append(JsonString(g.Text));
                        sb.Append('}');
                    }
                    sb.Append(']');
                }
            }
            else
            {
                sb.Append(",\"error\":").Append(JsonString(r.Error));
                sb.Append(",\"describe\":").Append(JsonString(r.Describe));
            }
            sb.Append('}');
            return sb.ToString();
        }

        // 数値。小数点以下は必要なぶんだけ出す(1.5 / 12 / 0.25)。
        static string Number(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "0";

            string t = v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            return t;
        }

        // JSON の文字列リテラル
        public static string JsonString(string s)
        {
            if (s == null) return "null";

            StringBuilder sb = new();
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }
}
