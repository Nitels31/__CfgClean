using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace CfgClean.Tests;

/// <summary>Unit tests for the small Core helpers: diff, the assignment-chain
/// flattener, text reading, language-version mapping, Unity detection and
/// localization key parity across the shipped languages.</summary>
public class SupportTests
{
    // ------------------------------------------------------------- TextDiff

    [Fact]
    public void Diff_TwoDistantChanges_ProduceTwoHunks()
    {
        var oldLines = new List<string>();
        var newLines = new List<string>();
        for (int i = 1; i <= 40; i++)
        {
            oldLines.Add("line " + i);
            newLines.Add(i == 2 || i == 38 ? "changed " + i : "line " + i);
        }
        string diff = TextDiff.Unified("f.cs", string.Join("\n", oldLines), string.Join("\n", newLines));
        Assert.Equal(2, CountOccurrences(diff, "@@ -"));
        Assert.Contains("-line 2", diff);
        Assert.Contains("+changed 38", diff);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0, i = 0;
        while ((i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { count++; i += needle.Length; }
        return count;
    }

    [Fact]
    public void Diff_IdenticalText_ReturnsEmpty()
    {
        Assert.Equal("", TextDiff.Unified("f.cs", "a\nb\n", "a\nb\n"));
    }

    [Fact]
    public void Diff_SingleChange_OneHunk()
    {
        string diff = TextDiff.Unified("f.cs", "a\nb\nc\n", "a\nB\nc\n");
        Assert.Equal(1, CountOccurrences(diff, "@@ -"));
        Assert.Contains("-b", diff);
        Assert.Contains("+B", diff);
    }

    // ------------------------------------------------ AssignmentChainFlattener

    [Fact]
    public void Flattener_DeepChain_RemovesRedundantParens()
    {
        var sb = new StringBuilder("x = ");
        for (int i = 1; i <= 20; i++) sb.Append("(a").Append(i).Append(" = ");
        sb.Append("42");
        for (int i = 1; i <= 20; i++) sb.Append(')');
        sb.Append(';');
        string flat = AssignmentChainFlattener.Flatten(sb.ToString());
        Assert.DoesNotContain("(a1", flat);
        Assert.Contains("x = a1 = a2", flat);
        Assert.EndsWith("42;", flat);
    }

    [Fact]
    public void Flattener_ShallowChain_IsLeftAlone()
    {
        const string src = "x = (a1 = 42);";
        Assert.Equal(src, AssignmentChainFlattener.Flatten(src));
    }

    [Fact]
    public void Flattener_InterpolatedString_IsLeftAlone()
    {
        var sb = new StringBuilder("x = ");
        for (int i = 1; i <= 20; i++) sb.Append("(a").Append(i).Append(" = ");
        sb.Append("42");
        for (int i = 1; i <= 20; i++) sb.Append(')');
        sb.Append("; var s = $\"v={x}\";");
        Assert.Equal(sb.ToString(), AssignmentChainFlattener.Flatten(sb.ToString()));
    }

    // ----------------------------------------------------- EditorRegionStripper

    [Fact]
    public void EditorStrip_RemovesEditorBlocksAndUsings_KeepsElseBranch()
    {
        string src = string.Join("\n",
            "using UnityEditor;",
            "using System;",
            "class C {",
            "#if UNITY_EDITOR",
            "    void EditorOnly() { }",
            "#else",
            "    void RuntimeOnly() { }",
            "#endif",
            "    void Always() { }",
            "}");
        string stripped = EditorRegionStripper.Strip(src, out int removed);
        Assert.True(removed >= 2, "expected using + region removal, got " + removed);
        Assert.DoesNotContain("UnityEditor", stripped);
        Assert.DoesNotContain("EditorOnly", stripped);
        Assert.Contains("RuntimeOnly", stripped);
        Assert.Contains("void Always", stripped);
        Assert.Contains("using System;", stripped);
    }

    [Fact]
    public void EditorStrip_NoEditorCode_IsUnchanged()
    {
        const string src = "class C {\n#if DEBUG\n    void M() { }\n#endif\n}\n";
        Assert.Equal(src, EditorRegionStripper.Strip(src, out int removed));
        Assert.Equal(0, removed);
    }

    [Fact]
    public void EditorStrip_DirectiveInsideString_IsNotTouched()
    {
        string src = "class C {\n    string s = @\"\n#if UNITY_EDITOR\n\";\n}\n";
        // The directive-looking line lives inside a verbatim string; the
        // stripper's lexical tracking must not treat it as a directive.
        string stripped = EditorRegionStripper.Strip(src, out _);
        Assert.Contains("#if UNITY_EDITOR", stripped);
    }

    // ------------------------------------------------------- SourceTextReader

    private static string TempFile(byte[] bytes)
    {
        string p = Path.Combine(Path.GetTempPath(), "cfgclean-test-" + Guid.NewGuid().ToString("N") + ".cs");
        File.WriteAllBytes(p, bytes);
        return p;
    }

    [Fact]
    public void Reader_Utf8Bom_IsDecodedAndBomStripped()
    {
        string p = TempFile(new UTF8Encoding(true).GetBytes("héllo"));
        try
        {
            string text = SourceTextReader.ReadText(p, out Encoding enc);
            Assert.Equal("héllo", text);
            Assert.Equal(65001, enc.CodePage);
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public void Reader_NonUtf8_FallsBackToBytePreservingLatin1()
    {
        string p = TempFile(new byte[] { 0xE9 }); // 'é' in Latin1, invalid UTF-8 alone
        try
        {
            string text = SourceTextReader.ReadText(p, out Encoding enc);
            Assert.Equal("é", text);
            Assert.Equal(Encoding.Latin1.CodePage, enc.CodePage);
        }
        finally { File.Delete(p); }
    }

    // --------------------------------------------------------- CSharpLanguage

    [Fact]
    public void CSharpLanguage_NormalizesAndMaps()
    {
        Assert.True(CSharpLanguage.TryNormalize("c# 7.3", out string v));
        Assert.Equal("7.3", v);
        Assert.False(CSharpLanguage.TryNormalize("bogus", out _));
        Assert.Equal(LanguageVersion.CSharp12, CSharpLanguage.ToLanguageVersion("12"));
        Assert.Equal(LanguageVersion.CSharp7_3, CSharpLanguage.ToLanguageVersion("nonsense"));
        Assert.Equal(DocumentationMode.Parse, CSharpLanguage.ToDocumentationMode("parse"));
    }

    // --------------------------------------------------------- UnityDetector

    [Fact]
    public void UnityDetector_SingleFileWithMeta_IsUnity()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cfgclean-unity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string cs = Path.Combine(dir, "A.cs");
            File.WriteAllText(cs, "class A {}");
            File.WriteAllText(cs + ".meta", "");
            var det = UnityDetector.Detect(cs, UnityMode.Auto, null);
            Assert.True(det.IsUnity);
            Assert.Equal("file-meta", det.Source);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void UnityDetector_ForcedModesWin()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cfgclean-unity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.True(UnityDetector.Detect(dir, UnityMode.On, null).IsUnity);
            var off = UnityDetector.Detect(dir, UnityMode.Off, null);
            Assert.False(off.IsUnity);
            Assert.Equal("forced-off", off.Source);
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------------------------------------------- localization parity

    [Fact]
    public void LanguageFiles_AllKeysMatchEnglish()
    {
        HashSet<string> KeysOf(string file)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.GetProperty("strings").EnumerateObject())
                keys.Add(prop.Name);
            return keys;
        }

        var en = KeysOf(Path.Combine(RepoRoot.LangDir, "en.json"));
        foreach (string code in new[] { "uk", "de", "pl" })
        {
            var other = KeysOf(Path.Combine(RepoRoot.LangDir, code + ".json"));
            var missing = new List<string>();
            foreach (string k in en) if (!other.Contains(k)) missing.Add(k);
            Assert.True(missing.Count == 0, code + ".json is missing keys: " + string.Join(", ", missing));
        }
    }
}
