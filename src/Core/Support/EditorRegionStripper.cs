using System;
using System.Collections.Generic;

// Removes UnityEditor-only regions from source text before parsing:
//   #if UNITY_EDITOR ... #endif            (whole block dropped)
//   #if UNITY_EDITOR ... #else ... #endif  (editor branch dropped, else kept)
//   using UnityEditor...;                  (using directive dropped)
//
// This runs as a pre-parse text pass (like the app layer's other lexical
// helpers) rather than a Roslyn rewrite, so directive/declaration counts
// computed on the parsed tree stay consistent. It is deliberately
// conservative: files with interpolated strings, or with unbalanced
// directives, are returned unchanged.
internal static class EditorRegionStripper
{
    private sealed class Frame
    {
        public bool ParentSuppressed;
        public bool CurrentSuppressed;
        public bool IsEditor;
        public bool SeenElse;
    }

    public static string Strip(string text, out int removed)
    {
        removed = 0;
        if (!text.Contains("UNITY_EDITOR", StringComparison.Ordinal)) return text;
        if (text.Contains("$\"", StringComparison.Ordinal) ||
            text.Contains("$@\"", StringComparison.Ordinal) ||
            text.Contains("@$\"", StringComparison.Ordinal))
            return text; // interpolated strings: stay conservative

        string eol = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        var output = new List<string>(lines.Length);
        var frames = new List<Frame>();

        int state = Normal;
        int rawQuotes = 0;
        char prev = '\0';

        bool Effective() => frames.Count > 0 && frames[frames.Count - 1].CurrentSuppressed;

        foreach (string line in lines)
        {
            bool atNormalStart = state == Normal;
            string trimmed = line.TrimStart();

            if (atNormalStart && trimmed.StartsWith('#'))
            {
                // Directive line: #if / #ifdef / #ifndef / #elif / #else / #endif / ...
                int i = 1;
                while (i < trimmed.Length && char.IsLetter(trimmed[i])) i++;
                string word = trimmed.Substring(1, i - 1);
                string rest = i < trimmed.Length ? trimmed.Substring(i).Trim() : "";

                switch (word)
                {
                    case "if":
                    case "ifdef":
                    case "ifndef":
                    {
                        bool editor = IsEditorCondition(word, rest);
                        bool parent = Effective();
                        frames.Add(new Frame
                        {
                            ParentSuppressed = parent,
                            CurrentSuppressed = parent || editor,
                            IsEditor = editor,
                        });
                        if (editor && !parent) removed++;
                        if (!editor && !parent) output.Add(line);
                        continue;
                    }
                    case "elif":
                    {
                        if (frames.Count == 0) { removed = 0; return text; }
                        Frame f = frames[frames.Count - 1];
                        if (f.IsEditor && !f.SeenElse)
                            f.CurrentSuppressed = f.ParentSuppressed || IsEditorCondition("if", rest);
                        else if (!f.CurrentSuppressed)
                            output.Add(line);
                        continue;
                    }
                    case "else":
                    {
                        if (frames.Count == 0) { removed = 0; return text; }
                        Frame f = frames[frames.Count - 1];
                        f.SeenElse = true;
                        if (f.IsEditor)
                            f.CurrentSuppressed = f.ParentSuppressed; // keep the non-editor branch
                        else if (!f.CurrentSuppressed)
                            output.Add(line);
                        continue;
                    }
                    case "endif":
                    {
                        if (frames.Count == 0) { removed = 0; return text; }
                        Frame f = frames[frames.Count - 1];
                        frames.RemoveAt(frames.Count - 1);
                        if (!f.IsEditor && !f.ParentSuppressed) output.Add(line);
                        continue;
                    }
                    default:
                        if (!Effective()) output.Add(line);
                        continue;
                }
            }

            if (!Effective())
            {
                if (atNormalStart && IsUnityEditorUsing(line))
                    removed++;
                else
                    output.Add(line);
            }
            ScanLine(line, ref state, ref prev, ref rawQuotes);
        }

        if (frames.Count != 0) { removed = 0; return text; } // unbalanced: bail out
        return string.Join(eol, output);
    }

    private static bool IsEditorCondition(string word, string rest)
    {
        if (word == "ifdef") return rest == "UNITY_EDITOR";
        if (word == "ifndef") return false;
        // #if UNITY_EDITOR  /  #if UNITY_EDITOR == true  (no negation/conjunctions)
        if (rest == "UNITY_EDITOR" || rest == "UNITY_EDITOR == true" || rest == "UNITY_EDITOR==true")
            return true;
        return rest.StartsWith("UNITY_EDITOR ", StringComparison.Ordinal) &&
               !rest.Contains('!') && !rest.Contains("||", StringComparison.Ordinal) &&
               !rest.Contains("&&", StringComparison.Ordinal);
    }

    private static bool IsUnityEditorUsing(string line)
    {
        string t = line.Trim();
        return t.StartsWith("using ", StringComparison.Ordinal) &&
               t.Contains("UnityEditor", StringComparison.Ordinal) &&
               t.EndsWith(';');
    }

    // ---- lexical state tracking across lines (strings/comments/raw strings) ----
    private const int Normal = 0, LineComment = 1, BlockComment = 2, Str = 3, Verbatim = 4, Chr = 5, Raw = 6;

    private static void ScanLine(string line, ref int state, ref char prev, ref int rawQuotes)
    {
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            switch (state)
            {
                case LineComment:
                    return; // rest of the line is a comment
                case BlockComment:
                    if (c == '*' && i + 1 < line.Length && line[i + 1] == '/') { i++; state = Normal; }
                    continue;
                case Str:
                    if (c == '\\') i++;
                    else if (c == '"') state = Normal;
                    continue;
                case Verbatim:
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') i++;
                    else if (c == '"') state = Normal;
                    continue;
                case Chr:
                    if (c == '\\') i++;
                    else if (c == '\'') state = Normal;
                    continue;
                case Raw:
                    if (c == '"')
                    {
                        int run = 1;
                        while (i + run < line.Length && line[i + run] == '"') run++;
                        i += run - 1;
                        if (run >= rawQuotes) state = Normal;
                    }
                    continue;
            }

            // Normal state.
            if (c == '/' && i + 1 < line.Length && line[i + 1] == '/') { state = LineComment; return; }
            if (c == '/' && i + 1 < line.Length && line[i + 1] == '*') { state = BlockComment; i++; continue; }
            if (c == '"' && i + 2 < line.Length && line[i + 1] == '"' && line[i + 2] == '"')
            {
                // Count the full quote run starting at i.
                int run = 0;
                while (i + run < line.Length && line[i + run] == '"') run++;
                rawQuotes = Math.Max(run, 3);
                state = Raw;
                prev = '"';
                i += run - 1;
                continue;
            }
            if (c == '"')
            {
                state = prev == '@' ? Verbatim : Str;
                prev = '"';
                continue;
            }
            if (c == '\'')
            {
                state = Chr;
                prev = '\'';
                continue;
            }
            if (!char.IsWhiteSpace(c)) prev = c;
        }
        // End of line: line comments and regular strings cannot span lines in
        // valid code (unterminated), reset them; block comments, verbatim and
        // raw strings carry over.
        if (state == LineComment || state == Str || state == Chr) state = Normal;
    }
}
