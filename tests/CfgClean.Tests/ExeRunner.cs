using System;
using System.Diagnostics;
using System.IO;

namespace CfgClean.Tests;

/// <summary>Runs the built CfgClean.exe as a black box. The exe is produced
/// by the project reference (into &lt;repo&gt;/build); if a developer runs the
/// tests without building the app first, it is built on demand.</summary>
internal static class ExeRunner
{
    private static readonly object Gate = new object();
    private static string? _exe;

    public static string Exe
    {
        get
        {
            if (_exe != null) return _exe;
            lock (Gate)
            {
                if (_exe != null) return _exe;
                string fromEnv = Environment.GetEnvironmentVariable("CFGCLEAN_EXE") ?? "";
                if (fromEnv.Length > 0 && File.Exists(fromEnv)) return _exe = fromEnv;
                if (File.Exists(RepoRoot.BuiltExe)) return _exe = RepoRoot.BuiltExe;
                if (File.Exists(Path.Combine(AppContext.BaseDirectory, "CfgClean.exe")))
                    return _exe = Path.Combine(AppContext.BaseDirectory, "CfgClean.exe");
                // Build it (dotnet build of the app project writes build\CfgClean.exe).
                var (code, output) = RunProcess("dotnet",
                    "build " + Quote(Path.Combine(RepoRoot.Path, "src", "CfgClean.csproj")) + " -c Release");
                if (code != 0 || !File.Exists(RepoRoot.BuiltExe))
                    throw new InvalidOperationException("Could not build CfgClean.exe for integration tests:\n" + output);
                return _exe = RepoRoot.BuiltExe;
            }
        }
    }

    private static string Quote(string s) => "\"" + s + "\"";

    public static (int Code, string Output) Run(params string[] args)
        => RunProcess(Exe, string.Join(" ", Array.ConvertAll(args, Quote)));

    private static (int Code, string Output) RunProcess(string fileName, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("failed to start " + fileName);
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        return (proc.ExitCode, stdoutTask.Result + stderrTask.Result);
    }
}
