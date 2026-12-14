using System.Text;

namespace Chuanshu;

static class AttachmentInput
{
    public static int Marker(string input)
    {
        for (int i = 0; i < input.Length; i++)
            if (input[i] == '@' && (i == 0 || char.IsWhiteSpace(input[i - 1]))) return i;
        return -1;
    }

    public static string[] Parse(string input, bool marked)
    {
        // An exact path can contain spaces and punctuation. Keep it intact when the entire input names it.
        string whole = input.Trim();
        if (marked && whole.StartsWith('@')) whole = whole[1..];
        if (Path.Exists(whole)) return [whole];

        var paths = new List<string>();
        var token = new StringBuilder();
        char quote = '\0';
        for (int i = 0; i < input.Length; i++)
        {
            char ch = input[i];
            if (quote != '\0')
            {
                if (ch != quote) token.Append(ch);
                else if (i + 1 < input.Length && input[i + 1] == quote) { token.Append(ch); i++; }
                else quote = '\0';
                continue;
            }
            if (ch is '"' or '\'') quote = ch;
            else if (ch == '\\' && !OperatingSystem.IsWindows() && i + 1 < input.Length)
                token.Append(input[++i]);
            else if (char.IsWhiteSpace(ch)) AddToken();
            else if (!(marked && ch == '@' && token.Length == 0)) token.Append(ch);
        }
        if (quote != '\0') return [];
        AddToken();
        return paths.ToArray();

        void AddToken()
        {
            if (token.Length == 0) return;
            paths.Add(token.ToString());
            token.Clear();
        }
    }

    public static bool TryFormat(string input, out string attachments)
    {
        attachments = "";
        var paths = Parse(input, marked: false);
        if (paths.Length == 0 || paths.Any(p => !Path.IsPathFullyQualified(p) || !Path.Exists(p)))
            return false;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        attachments = string.Join(' ', paths.Distinct(comparer).Select(p =>
            p.Any(char.IsWhiteSpace) || p.IndexOfAny(['"', '\'']) >= 0 ? "@\"" + p.Replace("\"", "\"\"") + "\"" : "@" + p));
        return true;
    }
}
