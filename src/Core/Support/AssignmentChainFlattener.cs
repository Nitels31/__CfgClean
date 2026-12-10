using System;
using System.Collections.Generic;
using System.Text;

// Extracted from Program.TextProcessing so the hand-written lexer can be unit-tested.
internal static class AssignmentChainFlattener
{
    // Roslyn's parser speculatively rescans for casts/lambdas at every '('; a decompiled
    // assignment chain like a = (b = (c = ...)) nested dozens deep makes ParseText blow
    // up super-linearly (minutes for a 32 KB file). The parentheses around a right-hand
    // side assignment are redundant (assignment is right-associative), so removing them
    // (a = b = c = expr) preserves semantics exactly and keeps such files parseable.
    // Applied only when paren depth is unusually high, never for interpolated strings.
    internal static string Flatten(string text)
    {
        if (text.Contains("$\"", StringComparison.Ordinal) ||
            text.Contains("$@\"", StringComparison.Ordinal) ||
            text.Contains("@$\"", StringComparison.Ordinal))
            return text;

        const int Normal = 0, LineComment = 1, BlockComment = 2, Str = 3, Verbatim = 4, Chr = 5, Raw = 6;
        int state = Normal;
        int rawQuotes = 0;
        int maxDepth = 0;
        char prev = '\0', prevPrev = '\0';
        var openIndex = new List<int>();
        var openCandidate = new List<bool>();
        var remove = new HashSet<int>();

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            switch (state)
            {
                case LineComment:
                    if (c == '\n') state = Normal;
                    continue;
                case BlockComment:
                    if (c == '*' && i + 1 < text.Length && text[i + 1] == '/') { i++; state = Normal; }
                    continue;
                case Str:
                    if (c == '\\') i++;
                    else if (c == '"') state = Normal;
                    continue;
                case Verbatim:
                    if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') i++;
                    else if (c == '"') state = Normal;
                    continue;
                case Chr:
                    if (c == '\\') i++;
                    else if (c == '\'') state = Normal;
                    continue;
                case Raw:
                    // A raw string ends at a run of at least as many quotes as
                    // it opened with; single quotes inside are content. (Files
                    // with interpolated strings return earlier, so interpolation
                    // holes never need scanning here.)
                    if (c == '"')
                    {
                        int run = 1;
                        while (i + run < text.Length && text[i + run] == '"') run++;
                        i += run - 1;
                        if (run >= rawQuotes) state = Normal;
                    }
                    continue;
            }

            // Normal state.
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/') { state = LineComment; i++; continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*') { state = BlockComment; i++; continue; }
            if (c == '"' && i + 2 < text.Length && text[i + 1] == '"' && text[i + 2] == '"')
            {
                int run = 3;
                while (i + run < text.Length && text[i + run] == '"') run++;
                rawQuotes = run;
                state = Raw;
                prevPrev = prev; prev = '"';
                i += run - 1;
                continue;
            }
            if (c == '"')
            {
                state = prev == '@' ? Verbatim : Str;
                prevPrev = prev; prev = '"';
                continue;
            }
            if (c == '\'')
            {
                state = Chr;
                prevPrev = prev; prev = '\'';
                continue;
            }
            if (c == '(')
            {
                openIndex.Add(i);
                openCandidate.Add(IsAssignmentParen(text, i, prev, prevPrev));
                if (openIndex.Count > maxDepth) maxDepth = openIndex.Count;
            }
            else if (c == ')' && openIndex.Count > 0)
            {
                int last = openIndex.Count - 1;
                if (openCandidate[last])
                {
                    int j = i + 1;
                    while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                    if (j >= text.Length || ";),]}".Contains(text[j]))
                    {
                        remove.Add(openIndex[last]);
                        remove.Add(i);
                    }
                }
                openIndex.RemoveAt(last);
                openCandidate.RemoveAt(last);
            }
            if (!char.IsWhiteSpace(c))
            {
                prevPrev = prev;
                prev = c;
            }
        }

        if (maxDepth <= 16 || remove.Count == 0) return text;

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
            if (!remove.Contains(i)) sb.Append(text[i]);
        return sb.ToString();
    }

    private static bool IsAssignmentParen(string text, int open, char prev, char prevPrev)
    {
        if (prev != '=') return false;
        if ("=<>!+-*/%&|^~".Contains(prevPrev)) return false;
        int j = open + 1;
        while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
        if (j >= text.Length || !(char.IsLetter(text[j]) || text[j] == '_')) return false;
        while (j < text.Length && (char.IsLetterOrDigit(text[j]) || text[j] == '_')) j++;
        while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
        return j < text.Length && text[j] == '=' &&
               (j + 1 >= text.Length || (text[j + 1] != '=' && text[j + 1] != '>'));
    }
}
