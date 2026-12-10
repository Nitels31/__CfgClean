using System;
using System.IO;

namespace CfgClean.Tests;

/// <summary>Locates the repository root (the folder holding CfgClean.sln)
/// by walking up from the test assembly directory.</summary>
internal static class RepoRoot
{
    public static readonly string Path = Find();

    private static string Find()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "CfgClean.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("CfgClean.sln not found above " + AppContext.BaseDirectory);
    }

    public static string SamplesDir => System.IO.Path.Combine(Path, "tests", "samples");
    public static string LangDir => System.IO.Path.Combine(Path, "assets", "lang");
    public static string BuiltExe => System.IO.Path.Combine(Path, "build", "CfgClean.exe");
}
