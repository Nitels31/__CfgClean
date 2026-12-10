// CfgClean v3 - Unity project detection.
//
// Unity writes a "<name>.meta" file next to every asset and every folder under Assets/.
// Auto mode therefore looks for the usual project markers first (ProjectSettings/, Library/,
// Packages/manifest.json) and falls back to .meta coverage: if nearly every entry has a sibling
// .meta file, the tree is treated as a Unity project.
using System;
using System.Collections.Generic;
using System.IO;

internal sealed class UnityDetection
{
    public bool IsUnity;
    public string Source = "auto";
    public int WithMeta;
    public int Total;
}

internal static class UnityDetector
{
    // Generated or tool-owned directories that never belong to the source tree.
    private static readonly HashSet<string> ServiceDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", ".vs", ".idea", ".cfgclean",
        "bin", "obj",
        "Library", "Temp", "Logs", "UserSettings", "MemoryCaptures", "Recordings",
        "Build", "Builds",
    };

    private static readonly HashSet<string> NoiseFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store", "Thumbs.db", "desktop.ini",
    };

    private const int MaxEntries = 20000;
    private const int MinEntries = 5;
    private const int MetaPercent = 95;

    public static UnityDetection Detect(string root, UnityMode mode, string? excludeDir)
    {
        var result = new UnityDetection();
        if (mode == UnityMode.On)
        {
            result.IsUnity = true;
            result.Source = "forced-on";
            return result;
        }
        if (mode == UnityMode.Off)
        {
            result.Source = "forced-off";
            return result;
        }

        string full = Path.GetFullPath(root);
        if (File.Exists(full))
        {
            if (File.Exists(full + ".meta"))
            {
                result.IsUnity = true;
                result.Source = "file-meta";
                return result;
            }

            string? parent = Path.GetDirectoryName(full);
            if (parent != null)
            {
                DetectDirectory(parent, result, excludeDir);
                if (result.IsUnity) result.Source = "parent-" + result.Source;
            }
            return result;
        }

        DetectDirectory(full, result, excludeDir);
        return result;
    }

    private static void DetectDirectory(string directory, UnityDetection result, string? excludeDir)
    {
        if (HasProjectMarker(directory))
        {
            result.IsUnity = true;
            result.Source = "marker";
            return;
        }

        string trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.GetFileName(trimmed).Equals("Assets", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(trimmed);
            if (parent != null && HasProjectMarker(parent))
            {
                result.IsUnity = true;
                result.Source = "assets-parent";
                return;
            }
        }

        CountMeta(directory, excludeDir, out int withMeta, out int total);
        result.WithMeta = withMeta;
        result.Total = total;
        if (total >= MinEntries && withMeta * 100L >= (long)total * MetaPercent)
        {
            result.IsUnity = true;
            result.Source = "meta";
        }
    }

    private static bool HasProjectMarker(string directory)
    {
        try
        {
            if (Directory.Exists(Path.Combine(directory, "ProjectSettings"))) return true;
            // A bare Library/ folder is not enough: plenty of non-Unity tools
            // use that name, and a false positive would skip Library/ sources
            // and switch dead-code handling. ProjectSettings/ (always present
            // in a real Unity project) or Packages/manifest.json are the markers.
            if (File.Exists(Path.Combine(directory, "ProjectSettings", "ProjectVersion.txt"))) return true;
            if (File.Exists(Path.Combine(directory, "Packages", "manifest.json"))) return true;
        }
        catch
        {
        }
        return false;
    }

    private static void CountMeta(string root, string? excludeDir, out int withMeta, out int total)
    {
        withMeta = 0;
        total = 0;
        string? excludePrefix = null;
        if (!string.IsNullOrEmpty(excludeDir))
            excludePrefix = Path.GetFullPath(excludeDir!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                            + Path.DirectorySeparatorChar;

        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(root));

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive,
        };

        int visited = 0;
        while (stack.Count > 0 && visited < MaxEntries)
        {
            string current = stack.Pop();
            FileSystemInfo[] entries;
            try { entries = new DirectoryInfo(current).GetFileSystemInfos("*", options); }
            catch { continue; }

            foreach (var entry in entries)
            {
                if (++visited > MaxEntries) break;
                string path = entry.FullName;

                if (excludePrefix != null && path.StartsWith(excludePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (entry is DirectoryInfo)
                {
                    if (ServiceDirs.Contains(entry.Name)) continue;
                    stack.Push(path);
                    // Unity creates a .meta sidecar for folders too.
                }
                else
                {
                    if (entry.Name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                    if (NoiseFiles.Contains(entry.Name)) continue;
                    if (IsSelfArtifactName(entry.Name)) continue;
                }

                total++;
                try
                {
                    if (File.Exists(path + ".meta")) withMeta++;
                }
                catch
                {
                }
            }
        }
    }

    private static bool IsSelfArtifactName(string name)
        => name.StartsWith("_cfgclean_", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("cfgclean_report.txt", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("cfgclean_report.json", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("cfgclean_diff.txt", StringComparison.OrdinalIgnoreCase);
}
