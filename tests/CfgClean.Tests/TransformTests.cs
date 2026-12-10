using System;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace CfgClean.Tests;

/// <summary>
/// Unit tests for the syntactic engine (CfgClean.Core), driving CfgRewriter
/// directly to a fixed point - the same loop the CLI runs per file.
/// </summary>
public class TransformTests
{
    private static string Transform(string source, Action<TransformOptions>? configure = null)
    {
        var tree = CSharpSyntaxTree.ParseText(source,
            new CSharpParseOptions(LanguageVersion.CSharp7_3));
        SyntaxNode current = tree.GetRoot();
        for (int pass = 0; pass < 20; pass++)
        {
            var options = new TransformOptions { Eol = "\n" };
            configure?.Invoke(options);
            var rw = new CfgRewriter(current, options);
            SyntaxNode? next = rw.Visit(current);
            if (next == null || !rw.Changed || ReferenceEquals(next, current)) break;
            current = next;
        }
        return current.NormalizeWhitespace().ToFullString();
    }

    private static string TransformSampleFile(string name)
        => Transform(File.ReadAllText(Path.Combine(RepoRoot.SamplesDir, name)));

    [Fact]
    public void DeterministicStateMachine_IsFlattened()
    {
        string output = Transform(@"
internal sealed class C
{
    public int FlattenMe(int value)
    {
        int state = 0;
        int acc = 0;
        while (true)
        {
            switch (state)
            {
                case 0:
                    acc = value * 2;
                    state = 1;
                    continue;
                case 1:
                    acc += 7;
                    state = 2;
                    continue;
                case 2:
                    return acc;
            }
            break;
        }
    }
}");
        Assert.Contains("value * 2", output);
        Assert.DoesNotContain("switch", output);
        Assert.DoesNotContain("while (true)", output);
    }

    [Fact]
    public void RealLoopWithVariableSwitch_StaysUntouched()
    {
        string output = Transform(@"
internal sealed class C
{
    public int RealLoop(int n)
    {
        while (true)
        {
            switch (n)
            {
                case 0:
                    return 10;
                default:
                    n--;
                    if (n < 0)
                        return 0;
                    break;
            }
            if (n == 3)
                break;
        }
        return n;
    }
}");
        Assert.Contains("while (true)", output);
        Assert.Contains("switch (n)", output);
    }

    [Fact]
    public void ConstantIf_IsFoldedToTakenBranch()
    {
        string output = Transform(@"
internal static class C
{
    public static int F()
    {
        if (true)
            return 1;
        else
            return 2;
    }
}");
        Assert.Contains("return 1;", output);
        Assert.DoesNotContain("return 2;", output);
    }

    [Fact]
    public void LambdaCapturedConstLocal_IsNotSubstituted()
    {
        string output = TransformSampleFile("DecompiledSample.cs");
        // Captured() must keep its local: "() => n" with the declaration present.
        Assert.Contains("() => n", output);
        Assert.Contains("int n = 5;", output);
    }

    [Fact]
    public void SoundnessEdge_KeepsMeaning()
    {
        string output = TransformSampleFile("SoundnessEdge.cs");
        // Unsigned arithmetic must not be folded to a signed literal.
        Assert.Contains("~0u == 4294967295u", output);
        Assert.Contains("0u - 1u == 4294967295u", output);
        // Throwing condition (division) must survive.
        Assert.Contains("x / y == 0", output);
        // Property side effect must survive.
        Assert.Contains("if (Flag)", output);
        // Double additions must not be merged.
        Assert.Contains("d = d + 1;", output);
        Assert.Contains("d = d + 2;", output);
        Assert.DoesNotContain("d = d + 3;", output);
        Assert.DoesNotContain("d + (3)", output);
    }

    [Fact]
    public void RegressionCritical_KeepsMeaning()
    {
        string output = TransformSampleFile("RegressionCritical.cs");
        // An infinite loop must not be deleted into a fall-through return.
        Assert.Contains("NeverReturns", output);
        Assert.Contains("while (true)", output);
    }

    [Fact]
    public void StripDebugLog_RemovesPureCalls_KeepsSideEffects()
    {
        string output = Transform(@"
internal static class Debug
{
    public static void Log(object message) { }
}
internal sealed class C
{
    private void M(int x)
    {
        Debug.Log(""hello"");
        Debug.Log(x + 1);
        Debug.Log(System.Console.WriteLine(""side effect""));
    }
}", o => o.StripDebugLog = true);
        Assert.DoesNotContain("hello", output);
        Assert.DoesNotContain("x + 1", output);
        Assert.Contains("Console.WriteLine", output);
    }

    [Fact]
    public void EmptyUnityCallbacks_RemovedOnlyForUnityTypes()
    {
        string output = Transform(@"
internal sealed class Player : MonoBehaviour
{
    private void Update() { }
    private void Awake() { counter++; }
    private int counter;
}
internal sealed class Plain
{
    private void Update() { }
}", o => o.RemoveEmptyUnityCallbacks = true);
        // Player.Update removed, Plain.Update kept, non-empty Awake kept.
        Assert.Contains("class Player", output);
        Assert.Contains("void Awake()", output);
        Assert.Contains("class Plain", output);
        Assert.Equal(1, output.Split("void Update()").Length - 1);
    }

    [Fact]
    public void Transform_IsIdempotent_OnSamples()
    {
        foreach (string name in Directory.GetFiles(RepoRoot.SamplesDir, "*.cs"))
        {
            string once = Transform(File.ReadAllText(name));
            string twice = Transform(once);
            Assert.True(string.Equals(once, twice, StringComparison.Ordinal),
                Path.GetFileName(name) + " is not idempotent");
        }
    }
}
