using Xunit;

namespace CfgClean.Tests;

/// <summary>CLI surface tests (--help/--version/error messages), run against
/// the real executable.</summary>
public class CliTests
{
    [Fact]
    public void Help_JustHelp_PrintsUsageAndExitsZero()
    {
        var (code, output) = ExeRunner.Run("--help");
        Assert.Equal(0, code);
        Assert.Contains("usage: CfgClean", output);
        Assert.Contains("--threads", output);
    }

    [Fact]
    public void Help_AfterMode_PrintsUsageInsteadOfTreatingItAsPath()
    {
        var (code, output) = ExeRunner.Run("transform", "--help");
        Assert.Equal(0, code);
        Assert.Contains("usage: CfgClean", output);
        Assert.DoesNotContain("Not found", output);
    }

    [Fact]
    public void Version_PrintsToolVersion()
    {
        var (code, output) = ExeRunner.Run("--version");
        Assert.Equal(0, code);
        Assert.Contains("CfgClean 3.0.0", output);
    }

    [Fact]
    public void UnknownFlag_IsReportedByName()
    {
        var (code, output) = ExeRunner.Run("transform", RepoRoot.SamplesDir, "--bogus-flag");
        Assert.NotEqual(0, code);
        Assert.Contains("unknown option '--bogus-flag'", output);
    }

    [Fact]
    public void FlagWithoutValue_IsReportedByName()
    {
        var (code, output) = ExeRunner.Run("transform", RepoRoot.SamplesDir, "--threads");
        Assert.NotEqual(0, code);
        Assert.Contains("option --threads requires a value", output);
    }

    [Fact]
    public void BadIntegerFlag_IsReportedByName()
    {
        var (code, output) = ExeRunner.Run("transform", RepoRoot.SamplesDir, "--timeout", "abc");
        Assert.NotEqual(0, code);
        Assert.Contains("option --timeout expects an integer", output);
    }

    [Fact]
    public void UnknownMode_IsReported()
    {
        var (code, output) = ExeRunner.Run("frobnicate", RepoRoot.SamplesDir);
        Assert.NotEqual(0, code);
        Assert.Contains("unknown mode 'frobnicate'", output);
    }
}
