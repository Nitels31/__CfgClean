// Minimal line-based unified diff used by --diff. It is a review aid, not a patch format:
// a very large changed region falls back to "remove all / add all".
using System;
using System.Collections.Generic;
using System.Text;

internal static class TextDiff
{
    private const int MaxLcsCells = 1_000_000;
    private const int MaxLinesPerFile = 4000;

    public static string Unified(string label, string oldText, string newText)
    {
        string[] a = Split(oldText);
        string[] b = Split(newText);

        int prefix = 0;
        while (prefix < a.Length && prefix < b.Length &&
               string.Equals(a[prefix], b[prefix], StringComparison.Ordinal))
            prefix++;

        int endA = a.Length, endB = b.Length;
        while (endA > prefix && endB > prefix &&
               string.Equals(a[endA - 1], b[endB - 1], StringComparison.Ordinal))
        {
            endA--;
            endB--;
        }

        int oldStart = Math.Max(0, prefix - 3);
        int tailContext = Math.Min(3, a.Length - endA);
        int oldCount = endA - oldStart + tailContext;
        int newCount = endB - oldStart + tailContext;

        var sb = new StringBuilder();
        sb.Append("--- a/").Append(label).Append('\n');
        sb.Append("+++ b/").Append(label).Append('\n');
        sb.Append("@@ -").Append(oldStart + 1).Append(',').Append(oldCount)
          .Append(" +").Append(oldStart + 1).Append(',').Append(newCount).Append(" @@\n");

        int emitted = 0;
        void Line(char marker, string text)
        {
            if (emitted >= MaxLinesPerFile) return;
            sb.Append(marker).Append(text).Append('\n');
            emitted++;
        }

        for (int i = oldStart; i < prefix; i++) Line(' ', a[i]);

        int n = endA - prefix;
        int m = endB - prefix;
        if ((long)n * m <= MaxLcsCells)
            EmitLcs(a, b, prefix, n, m, Line);
        else
        {
            for (int i = 0; i < n; i++) Line('-', a[prefix + i]);
            for (int i = 0; i < m; i++) Line('+', b[prefix + i]);
        }

        for (int i = 0; i < tailContext; i++) Line(' ', a[endA + i]);
        if (emitted >= MaxLinesPerFile)
            sb.Append("... diff truncated ...\n");
        sb.Append('\n');
        return sb.ToString();
    }

    private static void EmitLcs(string[] a, string[] b, int offset, int n, int m, Action<char, string> line)
    {
        var lcs = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
            for (int j = m - 1; j >= 0; j--)
                lcs[i, j] = string.Equals(a[offset + i], b[offset + j], StringComparison.Ordinal)
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (string.Equals(a[offset + x], b[offset + y], StringComparison.Ordinal))
            {
                line(' ', a[offset + x]);
                x++;
                y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                line('-', a[offset + x]);
                x++;
            }
            else
            {
                line('+', b[offset + y]);
                y++;
            }
        }
        while (x < n) line('-', a[offset + x++]);
        while (y < m) line('+', b[offset + y++]);
    }

    private static string[] Split(string text)
    {
        if (text.IndexOf('\r') >= 0) text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return text.Split('\n');
    }
}
