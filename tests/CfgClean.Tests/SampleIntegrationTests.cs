using System;
using System.IO;
using Xunit;

namespace CfgClean.Tests;

/// <summary>
/// End-to-end tests over the manual sample corpus: transform, validate from
/// disk, and a second transform that must be a no-op (idempotency).
/// </summary>
public class SampleIntegrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "cfgclean-it-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
        GC.SuppressFinalize(this);
    }

    private string Out(string name) => Path.Combine(_dir, name);

    [Fact]
    public void Samples_TransformValidateAndIdempotent()
    {
        string outDir = Out("cleaned");
        var (code, output) = ExeRunner.Run("transform", RepoRoot.SamplesDir,
            "--out", outDir, "--copy-unchanged");
        Assert.True(code == 0, "transform failed:\n" + output);
        Assert.Contains("changed=9", output);
        Assert.Contains("nonIdempotent=0", output);

        string decompiled = File.ReadAllText(Path.Combine(outDir, "DecompiledSample.cs"));
        Assert.Contains("value * 2", decompiled);
        Assert.DoesNotContain("switch (state)", decompiled);

        string soundness = File.ReadAllText(Path.Combine(outDir, "SoundnessEdge.cs"));
        Assert.Contains("~0u == 4294967295u", soundness);
        Assert.Contains("x / y == 0", soundness);

        Assert.True(File.Exists(Path.Combine(outDir, "_cfgclean_report.json")),
            "machine-readable report missing");

        var (vcode, vout) = ExeRunner.Run("validate", outDir);
        Assert.True(vcode == 0, "validate failed:\n" + vout);
        Assert.Contains("invalid=0", vout);

        // The second run over its own output must change nothing.
        var (code2, output2) = ExeRunner.Run("transform", outDir, "--out", Out("cleaned2"));
        Assert.True(code2 == 0, "second transform failed:\n" + output2);
        Assert.Contains("changed=0 written=0", output2);
    }

    [Fact]
    public void PreserveFormatting_KeepsOriginalLayout()
    {
        string srcDir = Out("src");
        Directory.CreateDirectory(srcDir);
        string file = Path.Combine(srcDir, "Tiny.cs");
        File.WriteAllText(file,
            "class C{int F(){int x=1;return x;}}\n");

        string dst = Path.Combine(_dir, "Tiny.out.cs");
        var (code, output) = ExeRunner.Run("transform", file,
            "--out-file", dst, "--preserve-formatting");
        Assert.True(code == 0, "transform failed:\n" + output);

        string text = File.ReadAllText(dst);
        Assert.Contains("class C{", text);          // layout preserved, not normalized
        Assert.DoesNotContain("int x", text);       // const local still substituted away
        Assert.Contains("return", text);
    }

    [Fact]
    public void SemanticDeep_RunsCleanOnSamples()
    {
        string outDir = Out("deep");
        var (code, output) = ExeRunner.Run("transform", RepoRoot.SamplesDir,
            "--out", outDir, "--semantic-deep");
        Assert.True(code == 0, "semantic-deep transform failed:\n" + output);
        Assert.Contains("badOutput=0", output);
        Assert.Contains("nonIdempotent=0", output);
    }
}
