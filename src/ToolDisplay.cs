using System.Collections.Generic;

namespace Tau
{
    // 実行時・保存する steps・履歴再表示で同じ書式を使う。
    static class ToolDisplay
    {
        public static string Step(string name, string detail)
        {
            return "Tool: " + (string.IsNullOrEmpty(name) ? "?" : name)
                + (string.IsNullOrEmpty(detail) ? "" : "  " + detail);
        }

        public static string Detail(string name, string argsJson)
        {
            Dictionary<string, object> args;
            try { args = Json.Parse(argsJson) as Dictionary<string, object>; }
            catch { return ""; }
            if (args == null) return "";

            string cmd = Arg(args, "cmd");
            string path = Arg(args, "path");
            string pattern = Arg(args, "pattern");
            string url = Arg(args, "url");
            string method = Arg(args, "method");
            string sheet = Arg(args, "sheet");

            if (name == "shell") return cmd;
            if (name == "read_file" || name == "write_file" || name == "list_dir")
                return pattern.Length > 0 ? path + "  [" + pattern + "]" : path;
            if (name == "edit")
            {
                // 何をどう変えるかを 1 行で示す。長い本文は切り詰める。
                string oldText = Arg(args, "oldText");
                string newText = Arg(args, "newText");
                return path + "  " + Short(oldText) + " -> " + Short(newText);
            }
            if (name == "read_document" || name == "read_pdf"
                || name == "read_docx" || name == "read_xlsx")
            {
                string detail = sheet.Length > 0 ? path + "  [" + sheet + "]" : path;
                string offset = Arg(args, "offset");
                if (offset.Length > 0 && offset != "0") detail += "  @" + offset;
                return detail;
            }
            if (name == "curl") return (method.Length > 0 ? method + " " : "") + url;
            if (cmd.Length > 0) return cmd;
            if (path.Length > 0) return path;
            return url;
        }

        // 表示用に 1 行へまとめる。
        static string Short(string s)
        {
            if (string.IsNullOrEmpty(s)) return "(empty)";
            s = s.Replace("\r", "").Replace("\n", "\\n").Trim();
            if (s.Length > 40) s = s.Substring(0, 40) + "...";
            return s;
        }

        static string Arg(Dictionary<string, object> args, string key)
        {
            return args.TryGetValue(key, out object value) ? Json.AsString(value).Trim() : "";
        }
    }
}
