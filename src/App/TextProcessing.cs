using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static partial class Program
{
    private static int CountDecls(SyntaxNode root) => root.DescendantNodes().Count(n =>
        n is BaseTypeDeclarationSyntax || n is BaseMethodDeclarationSyntax ||
        n is BasePropertyDeclarationSyntax || n is BaseFieldDeclarationSyntax || n is DelegateDeclarationSyntax);

    private static int CountDirectives(SyntaxNode root)
        => root.DescendantTrivia(descendIntoTrivia: true).Count(t => t.IsDirective);

    // Removes blank lines but never a blank line that lives inside a multi-line token
    // (verbatim/interpolated strings) or a multi-line comment.
    private static string CompactBlankLines(string output, SyntaxTree tree, string eol, CancellationToken ct)
    {
        var root = tree.GetRoot(ct);
        var protectedLines = new HashSet<int>();

        foreach (var token in root.DescendantTokens())
        {
            if (token.Text.IndexOf('\n') < 0) continue;
            var span = tree.GetLineSpan(token.Span, ct);
            for (int line = span.StartLinePosition.Line; line <= span.EndLinePosition.Line; line++)
                protectedLines.Add(line);
        }
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
        {
            if (!trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) &&
                !trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia) &&
                !trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                continue;
            if (trivia.ToFullString().IndexOf('\n') < 0) continue;
            var span = tree.GetLineSpan(trivia.Span, ct);
            for (int line = span.StartLinePosition.Line; line <= span.EndLinePosition.Line; line++)
                protectedLines.Add(line);
        }

        bool trailingNewline = output.EndsWith('\n');
        string normalized = output.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        var kept = new List<string>(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim().Length == 0 && !protectedLines.Contains(i)) continue;
            kept.Add(lines[i]);
        }

        string result = string.Join(eol, kept);
        if (trailingNewline && !result.EndsWith(eol, StringComparison.Ordinal)) result += eol;
        return result;
    }

    // Copy every non-C# file so the output folder is a complete project mirror.
    // WalkTree prunes service directories and the output directory itself,
    // and counts/reports directories it cannot read.
    private static void MirrorNonCodeFiles(string root, string outDir, bool unity)
    {
        WalkTree(root, unity, outDir, fi =>
        {
            string p = fi.FullName;
            try
            {
                if (p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return;
                if (IsSelfArtifactName(fi.Name)) return;

                string dest = DestPath(p, outDir);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(p, dest, true);
                Interlocked.Increment(ref _copied);
            }
            catch (Exception ex) { Log(LogLevel.Error, "[MIRROR FAIL] " + p + " :: " + ex.Message); }
        });
    }

    private static bool IsSelfArtifactName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.StartsWith("_cfgclean_", StringComparison.OrdinalIgnoreCase)) return true;
        return name.Equals("cfgclean_report.txt", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("cfgclean_report.json", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("cfgclean_diff.txt", StringComparison.OrdinalIgnoreCase);
    }

    // Resolves symlinks/junctions in the longest existing prefix of a path,
    // so containment checks cannot be fooled by a link inside the output
    // directory pointing outside it (GetFullPath alone does not resolve links).
    private static string ResolveLinks(string path)
    {
        string full = Path.GetFullPath(path);
        for (int iter = 0; iter < 40; iter++)
        {
            string cur = full;
            string suffix = "";
            while (!Directory.Exists(cur) && !File.Exists(cur))
            {
                string? parent = Path.GetDirectoryName(cur);
                if (parent == null || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
                suffix = Path.Combine(Path.GetFileName(cur), suffix);
                cur = parent;
            }
            FileSystemInfo? info = Directory.Exists(cur) ? new DirectoryInfo(cur)
                : File.Exists(cur) ? new FileInfo(cur) : null;
            if (info == null || (info.Attributes & FileAttributes.ReparsePoint) == 0) break;
            var target = info.ResolveLinkTarget(true);
            if (target == null) break;
            full = Path.GetFullPath(Path.Combine(target.FullName, suffix));
        }
        return full;
    }

    private static string DestPath(string file, string outDir)
    {
        if (_outFile != null) return _outFile;
        string rel = Path.GetRelativePath(_rootDir, file);
        string dest = Path.GetFullPath(Path.Combine(outDir, rel));
        string prefix = ResolveLinks(outDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        string resolvedDest = ResolveLinks(dest);
        if (!resolvedDest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new SafetyAbortException("destination escapes output directory: " + rel);
        return dest;
    }

    private static SyntaxTree ParseTree(string text, string path, CancellationToken ct)
        => CSharpSyntaxTree.ParseText(AssignmentChainFlattener.Flatten(text), Opts, path, cancellationToken: ct);
    private static string Describe(Diagnostic d, string file)
        => $"{file}({d.Location.GetLineSpan().StartLinePosition.Line + 1}): {d.Id} {d.GetMessage()}";

    private static void RecordExample(Verdict v, string file, SyntaxNode n)
    {
        var q = Examples.GetOrAdd(v, _ => new ConcurrentQueue<string>());
        if (q.Count >= 40) return;
        int line = n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        q.Enqueue(file + ":" + line);
    }
}
