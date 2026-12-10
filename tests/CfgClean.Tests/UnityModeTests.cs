using System;
using System.IO;
using Xunit;

namespace CfgClean.Tests;

/// <summary>End-to-end tests for the Unity-specific modes: presets, YAML
/// reference protection for semantic-deep, editor stripping and IL2CPP
/// dummy-file skipping.</summary>
public class UnityModeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "cfgclean-unity-it-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
        GC.SuppressFinalize(this);
    }

    private string Project(string name, params (string Rel, string Content)[] files)
    {
        string root = Path.Combine(_dir, name);
        foreach (var (rel, content) in files)
        {
            string p = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, content);
        }
        return root;
    }

    [Fact]
    public void PresetRelease_StripsDebugLogsAndEmptyCallbacks()
    {
        string root = Project("release",
            ("Player.cs",
@"using UnityEngine;
internal sealed class Player : MonoBehaviour
{
    private void Start() { Debug.Log(""spawned""); }
    private void Update() { }
    private void FixedUpdate() { DoWork(); }
    private void DoWork() { counter++; }
    private int counter;
}
"));
        string outDir = Path.Combine(_dir, "release-out");
        var (code, output) = ExeRunner.Run("transform", root,
            "--out", outDir, "--unity-preset", "release");
        Assert.True(code == 0, "transform failed:\n" + output);
        string text = File.ReadAllText(Path.Combine(outDir, "Player.cs"));
        Assert.DoesNotContain("Debug.Log", text);
        Assert.DoesNotContain("void Update", text);
        Assert.Contains("void FixedUpdate", text);
        Assert.Contains("DoWork", text);
    }

    [Fact]
    public void PresetPreserve_KeepsOriginalLayout()
    {
        string root = Project("preserve",
            ("Tiny.cs", "class C{int F(){int x=1;return x;}}\n"));
        string dst = Path.Combine(_dir, "Tiny.out.cs");
        var (code, output) = ExeRunner.Run("transform", Path.Combine(root, "Tiny.cs"),
            "--out-file", dst, "--unity-preset", "preserve");
        Assert.True(code == 0, "transform failed:\n" + output);
        Assert.Contains("class C{", File.ReadAllText(dst));
    }

    [Fact]
    public void PresetUnknown_IsReportedByName()
    {
        var (code, output) = ExeRunner.Run("transform", RepoRoot.SamplesDir,
            "--unity-preset", "bogus");
        Assert.NotEqual(0, code);
        Assert.Contains("option --unity-preset expects", output);
    }

    [Fact]
    public void YamlProtection_SafeDeep_KeepsYamlReferencedMethod()
    {
        const string player =
@"internal sealed class Player
{
    private void CalledFromPrefab() { counter++; }
    private void Dead() { counter++; }
    public int counter;
    public void Touch() { counter++; }
}
";
        const string prefab =
@"%YAML 1.1
GameObject:
  m_MethodName: CalledFromPrefab
";
        string root = Project("yaml",
            ("Player.cs", player),
            ("Player.prefab", prefab));

        // With YAML protection (default in Unity mode): CalledFromPrefab is
        // protected, the truly dead private method is removed by safe-deep.
        string outProtected = Path.Combine(_dir, "yaml-out-protected");
        var (code1, output1) = ExeRunner.Run("transform", root, "--out", outProtected,
            "--unity", "on", "--semantic-deep", "--unity-safe-deep");
        Assert.True(code1 == 0, "protected run failed:\n" + output1);
        string protectedText = File.ReadAllText(Path.Combine(outProtected, "Player.cs"));
        Assert.Contains("CalledFromPrefab", protectedText);
        Assert.DoesNotContain("void Dead", protectedText);
        Assert.Contains("unity yaml protection:", output1);

        // Without YAML protection the same safe-deep run removes both.
        string outUnprotected = Path.Combine(_dir, "yaml-out-unprotected");
        var (code2, output2) = ExeRunner.Run("transform", root, "--out", outUnprotected,
            "--unity", "on", "--semantic-deep", "--unity-safe-deep", "--no-unity-protect-yaml");
        Assert.True(code2 == 0, "unprotected run failed:\n" + output2);
        string unprotectedText = File.ReadAllText(Path.Combine(outUnprotected, "Player.cs"));
        Assert.DoesNotContain("CalledFromPrefab", unprotectedText);
        Assert.DoesNotContain("void Dead", unprotectedText);
    }

    [Fact]
    public void StripEditor_RemovesEditorCode_KeepsRuntimeBranch()
    {
        string root = Project("editor",
            ("Game.cs",
@"using UnityEditor;
using System;
internal sealed class Game
{
#if UNITY_EDITOR
    private void EditorOnly() { Console.WriteLine(1); }
#else
    private void RuntimeOnly() { Console.WriteLine(2); }
#endif
    private void Always() { Console.WriteLine(3); }
}
"));
        string outDir = Path.Combine(_dir, "editor-out");
        var (code, output) = ExeRunner.Run("transform", root,
            "--out", outDir, "--unity-strip-editor");
        Assert.True(code == 0, "transform failed:\n" + output);
        string text = File.ReadAllText(Path.Combine(outDir, "Game.cs"));
        Assert.DoesNotContain("UnityEditor", text);
        Assert.DoesNotContain("EditorOnly", text);
        Assert.Contains("RuntimeOnly", text);
        Assert.Contains("Always", text);
    }

    [Fact]
    public void UnityServiceDirs_ArePrunedOnlyAtRootLevel()
    {
        // Regression (found on a real SFS export): a nested source folder
        // named "Builds" (the rocket-builder UI) must stay in scope, while a
        // root-level Unity "Library" folder is generated junk and is pruned.
        string root = Project("prune",
            ("SFS/Builds/Builder.cs", "class Builder { void M() { if (true) { } } }\n"),
            ("Library/Junk.cs", "class Junk { void M() { if (true) { } } }\n"),
            ("Top.cs", "class Top { void M() { if (true) { } } }\n"));
        string outDir = Path.Combine(_dir, "prune-out");
        var (code, output) = ExeRunner.Run("transform", root,
            "--out", outDir, "--unity", "on", "--copy-unchanged");
        Assert.True(code == 0, "transform failed:\n" + output);
        Assert.True(File.Exists(Path.Combine(outDir, "SFS", "Builds", "Builder.cs")),
            "nested Builds source folder was pruned");
        Assert.True(File.Exists(Path.Combine(outDir, "Top.cs")));
        Assert.False(File.Exists(Path.Combine(outDir, "Library", "Junk.cs")),
            "root-level Library folder should be pruned");
    }

    [Fact]
    public void Il2Cpp_SkipsDummyStubFile()
    {
        const string stub =
@"internal sealed class Dummy
{
    private void A() { }
    private void B() { }
    private void D() { }
    private void E() { }
}
";
        string root = Project("il2cpp", ("Dummy.cs", stub));
        string outDir = Path.Combine(_dir, "il2cpp-out");
        var (code, output) = ExeRunner.Run("transform", root,
            "--out", outDir, "--copy-unchanged", "--unity-il2cpp");
        Assert.True(code == 0, "transform failed:\n" + output);
        Assert.Contains("[IL2CPP]", output);
        // Skipped files are copied byte-identical under --copy-unchanged.
        Assert.Equal(stub, File.ReadAllText(Path.Combine(outDir, "Dummy.cs")));
    }
}
