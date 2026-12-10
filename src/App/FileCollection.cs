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
    // ------------------------------------------------------------------ file collection
    private static readonly HashSet<string> BaseServiceDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", ".vs", ".idea", ".cfgclean", "bin", "obj",
    };

    // Unity regenerates these folders; they never contain hand-written source worth cleaning.
    private static readonly HashSet<string> UnityServiceDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Library", "Temp", "Logs", "UserSettings", "MemoryCaptures", "Recordings", "Build", "Builds",
    };

    private static List<FileEntry> Collect(string root, string? excludeDir, Options o)
    {
        var list = new List<FileEntry>();
        if (File.Exists(root))
        {
            var f = new FileInfo(root);
            list.Add(new FileEntry(f.FullName, f.Length));
            return list;
        }
        Regex[] includes = CompileGlobs(o.IncludePatterns);
        Regex[] excludes = CompileGlobs(o.ExcludePatterns);

        WalkTree(root, o.IsUnity, excludeDir, fi =>
        {
            if (!fi.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return;
            string rel = Path.GetRelativePath(root, fi.FullName);
            if (!PassesFilters(rel, includes, excludes)) return;
            list.Add(new FileEntry(fi.FullName, fi.Length));
        });
        list.Sort((a, b) => b.Length.CompareTo(a.Length));
        return list;
    }

    // Base service dirs (.git, bin, obj, ...) are pruned at any depth - they
    // never contain hand-written source. Unity's generated folders
    // (Library, Temp, Builds, ...) only exist at the project root, so they
    // are pruned only as direct children of the walk root: a nested source
    // folder that merely shares the name (SFS's own "Builds" rocket-builder
    // UI!) must stay in scope.
    private static bool IsServiceDirName(string name, bool unity, int depthFromRoot)
        => BaseServiceDirs.Contains(name) ||
           (unity && depthFromRoot <= 1 && UnityServiceDirs.Contains(name));

    // Manual recursive walk. Unlike a flat EnumerateFiles it prunes service
    // directories instead of enumerating them (a Unity Library/ can hold
    // 100k files), never descends into the excluded output directory, skips
    // system/reparse-point entries, and counts + logs directories it cannot
    // read instead of silently dropping their contents.
    private static void WalkTree(string root, bool unity, string? excludeDir, Action<FileInfo> onFile)
    {
        string? ex = excludeDir == null ? null : Path.GetFullPath(excludeDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((Path.GetFullPath(root), 0));
        while (pending.Count > 0)
        {
            var (dir, depth) = pending.Pop();
            if (ex != null && (dir + Path.DirectorySeparatorChar).StartsWith(ex, StringComparison.OrdinalIgnoreCase))
                continue;

            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(dir).GetFileSystemInfos();
            }
            catch (Exception ex2) when (ex2 is UnauthorizedAccessException || ex2 is IOException)
            {
                Interlocked.Increment(ref _inaccessible);
                Log(LogLevel.Warn, "[INACCESSIBLE] " + dir + " :: " + ex2.Message);
                continue;
            }

            foreach (var e in entries)
            {
                if ((e.Attributes & (FileAttributes.System | FileAttributes.ReparsePoint)) != 0) continue;
                if (e is DirectoryInfo di)
                {
                    if (!IsServiceDirName(e.Name, unity, depth + 1)) pending.Push((di.FullName, depth + 1));
                }
                else if (e is FileInfo fi)
                {
                    onFile(fi);
                }
            }
        }
    }

    // Text asset types whose YAML can reference C# members by name
    // (UnityEvents in scenes/prefabs, animation-clip function names, ...).
    private static readonly HashSet<string> YamlAssetExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".unity", ".prefab", ".asset", ".controller", ".anim", ".overridecontroller", ".mask",
    };

    private static readonly Regex IdentifierRegex = new Regex("[A-Za-z_][A-Za-z0-9_]*",
        RegexOptions.None, TimeSpan.FromSeconds(5));

    /// <summary>
    /// Collects every identifier mentioned in Unity YAML assets into
    /// <see cref="YamlProtectedNames"/>, so semantic-deep never removes a
    /// member that scenes/prefabs/clips call by name. Returns the number of
    /// asset files scanned. Files over 16 MB are skipped (giant scenes would
    /// cost more memory than the protection is worth in one pass).
    /// </summary>
    private static int CollectYamlProtectedNames(string root, string? excludeDir)
    {
        YamlProtectedNames.Clear();
        if (!Directory.Exists(root)) return 0;
        int files = 0;
        WalkTree(root, true, excludeDir, fi =>
        {
            string ext = Path.GetExtension(fi.Name);
            if (!YamlAssetExtensions.Contains(ext) || fi.Length > 16 * 1024 * 1024) return;
            string text;
            try { text = SourceTextReader.ReadText(fi.FullName, out _); }
            catch (Exception ex) { Log(LogLevel.Warn, "[YAML] could not read " + fi.FullName + " :: " + ex.Message); return; }
            files++;
            try
            {
                foreach (Match m in IdentifierRegex.Matches(text))
                    YamlProtectedNames.Add(m.Value);
            }
            catch (RegexMatchTimeoutException)
            {
                Log(LogLevel.Warn, "[YAML] identifier scan timed out for " + fi.FullName);
            }
        });
        return files;
    }

    private static string[] SplitPatterns(string? value)
        => (value ?? "").Split(PatternSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToArray();

    private static Regex[] CompileGlobs(string? patterns)
    {
        var list = new List<Regex>();
        foreach (string raw in SplitPatterns(patterns))
        {
            string pattern = raw.Replace('\\', '/');
            if (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern.Substring(2);
            if (pattern.Length > 0 && pattern[0] == '/') pattern = pattern.Substring(1);
            if (!pattern.Contains('/')) pattern = "**/" + pattern;

            var sb = new StringBuilder("^");
            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];
                if (c == '*')
                {
                    if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                    {
                        i++;
                        if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                        {
                            i++;
                            sb.Append("(?:.*/)?");
                        }
                        else
                        {
                            sb.Append(".*");
                        }
                    }
                    else
                    {
                        sb.Append("[^/]*");
                    }
                }
                else if (c == '?')
                {
                    sb.Append("[^/]");
                }
                else
                {
                    sb.Append(Regex.Escape(c.ToString()));
                }
            }
            sb.Append('$');
            try
            {
                // A match timeout keeps a pathological user glob from hanging the run.
                list.Add(new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100)));
            }
            catch
            {
                // A bad user pattern is ignored rather than failing the whole run.
            }
        }
        return list.ToArray();
    }

    private static bool PassesFilters(string relativePath, Regex[] includes, Regex[] excludes)
    {
        string path = relativePath.Replace('\\', '/');
        if (excludes.Length > 0 && excludes.Any(r => r.IsMatch(path))) return false;
        if (includes.Length == 0) return true;
        return includes.Any(r => r.IsMatch(path));
    }
}
