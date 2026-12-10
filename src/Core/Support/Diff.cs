// Line-based unified diff used by --diff. It is a review aid, not a patch
// format: changes far apart become separate hunks (3 lines of context each),
// and a very large changed region falls back to "remove all / add all".
using System;
using System.Collections.Generic;
using System.Text;

internal static class TextDiff
{
    private const int MaxLcsCells = 1_000_000;
    private const int MaxLinesPerFile = 4000;
    private const int Context = 3;

    private struct Op
    {
        public char Kind;      // ' ', '-' or '+'
        public string Text;
        public int OldIndex;   // index in the old lines ('+' ops: next old index)
        public int NewIndex;   // index in the new lines ('-' ops: next new index)
        public bool Changed => Kind != ' ';
    }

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

        int n = endA - prefix, m = endB - prefix;
        if (n == 0 && m == 0) return "";

        // One op list for the changed middle; positions are absolute in a/b.
        var ops = new List<Op>(n + m);
        if ((long)n * m <= MaxLcsCells)
        {
            EmitLcs(a, b, prefix, n, m, ops);
        }
        else
        {
            for (int i = 0; i < n; i++)
                ops.Add(new Op { Kind = '-', Text = a[prefix + i], OldIndex = prefix + i, NewIndex = prefix });
            for (int j = 0; j < m; j++)
                ops.Add(new Op { Kind = '+', Text = b[prefix + j], OldIndex = endA, NewIndex = prefix + j });
        }

        var sb = new StringBuilder();
        sb.Append("--- a/").Append(label).Append('\n');
        sb.Append("+++ b/").Append(label).Append('\n');

        int emitted = 0;
        bool truncated = false;
        void Line(char marker, string text)
        {
            if (truncated) return;
            if (emitted >= MaxLinesPerFile) { truncated = true; return; }
            sb.Append(marker).Append(text).Append('\n');
            emitted++;
        }

        int pos = 0;
        while (pos < ops.Count && !truncated)
        {
            while (pos < ops.Count && !ops[pos].Changed) pos++; // gap before next change
            if (pos >= ops.Count) break;

            int hunkStart = Math.Max(0, pos - Context);
            int lastChange = pos;
            int scan = pos;
            while (scan < ops.Count)
            {
                if (ops[scan].Changed) lastChange = scan;
                else if (scan > lastChange + 2 * Context) break; // gap too wide: new hunk
                scan++;
            }
            int hunkEnd = Math.Min(ops.Count - 1, lastChange + Context);

            int oldCount = 0, newCount = 0;
            for (int i = hunkStart; i <= hunkEnd; i++)
            {
                if (ops[i].Kind != '+') oldCount++;
                if (ops[i].Kind != '-') newCount++;
            }
            int oldStart = ops[hunkStart].OldIndex + (oldCount > 0 ? 1 : 0);
            int newStart = ops[hunkStart].NewIndex + (newCount > 0 ? 1 : 0);
            sb.Append("@@ -").Append(oldStart).Append(',').Append(oldCount)
              .Append(" +").Append(newStart).Append(',').Append(newCount).Append(" @@\n");

            for (int i = hunkStart; i <= hunkEnd; i++)
                Line(ops[i].Kind, ops[i].Text);

            pos = hunkEnd + 1;
        }

        if (truncated) sb.Append("... diff truncated ...\n");
        sb.Append('\n');
        return sb.ToString();
    }

    private static void EmitLcs(string[] a, string[] b, int offset, int n, int m, List<Op> ops)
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
                ops.Add(new Op { Kind = ' ', Text = a[offset + x], OldIndex = offset + x, NewIndex = offset + y });
                x++; y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                ops.Add(new Op { Kind = '-', Text = a[offset + x], OldIndex = offset + x, NewIndex = offset + y });
                x++;
            }
            else
            {
                ops.Add(new Op { Kind = '+', Text = b[offset + y], OldIndex = offset + x, NewIndex = offset + y });
                y++;
            }
        }
        while (x < n) { ops.Add(new Op { Kind = '-', Text = a[offset + x], OldIndex = offset + x, NewIndex = offset + y }); x++; }
        while (y < m) { ops.Add(new Op { Kind = '+', Text = b[offset + y], OldIndex = offset + x, NewIndex = offset + y }); y++; }
    }

    private static string[] Split(string text)
    {
        if (text.Contains('\r')) text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return text.Split('\n');
    }
}
