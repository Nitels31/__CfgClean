// CfgClean v3 - C# language version selection.
//
// The parser/validator can target any language version supported by the bundled
// Roslyn (C# 6 through C# 14). 7.3 stays the default because it is the
// conservative choice for decompiled sources.
using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

internal static class CSharpLanguage
{
    public const string Default = "7.3";

    // Canonical names, in the order shown in the settings dialog.
    public static readonly string[] Names =
    {
        "6", "7", "7.1", "7.2", "7.3",
        "8", "9", "10", "11", "12", "13", "14",
        "latest", "preview",
    };

    public static bool TryNormalize(string? value, out string canonical)
    {
        canonical = Default;
        string v = (value ?? "").Trim().ToLowerInvariant();
        if (v.StartsWith("c#", StringComparison.Ordinal)) v = v.Substring(2).Trim();
        else if (v.StartsWith("csharp", StringComparison.Ordinal)) v = v.Substring(6).Trim();

        switch (v)
        {
            case "6": case "6.0": canonical = "6"; return true;
            case "7": case "7.0": canonical = "7"; return true;
            case "7.1": canonical = "7.1"; return true;
            case "7.2": canonical = "7.2"; return true;
            case "7.3": canonical = "7.3"; return true;
            case "8": case "8.0": canonical = "8"; return true;
            case "9": case "9.0": canonical = "9"; return true;
            case "10": case "10.0": canonical = "10"; return true;
            case "11": case "11.0": canonical = "11"; return true;
            case "12": case "12.0": canonical = "12"; return true;
            case "13": case "13.0": canonical = "13"; return true;
            case "14": case "14.0": canonical = "14"; return true;
            case "latest": canonical = "latest"; return true;
            case "preview": canonical = "preview"; return true;
            case "default": canonical = Default; return true;
            default: return false;
        }
    }

    public static string Normalize(string? value)
        => TryNormalize(value, out string canonical) ? canonical : Default;

    // Documentation comment handling for the parser: none (skip), parse (build trees), diagnose (validate tags).
    public static readonly string[] DocumentationModes = { "none", "parse", "diagnose" };

    public static bool TryNormalizeDocumentationMode(string? value, out string canonical)
    {
        canonical = "none";
        switch ((value ?? "").Trim().ToLowerInvariant())
        {
            case "none": case "": canonical = "none"; return true;
            case "parse": canonical = "parse"; return true;
            case "diagnose": canonical = "diagnose"; return true;
            default: return false;
        }
    }

    public static string NormalizeDocumentationMode(string? value)
        => TryNormalizeDocumentationMode(value, out string canonical) ? canonical : "none";

    public static DocumentationMode ToDocumentationMode(string? value)
    {
        switch (NormalizeDocumentationMode(value))
        {
            case "parse": return DocumentationMode.Parse;
            case "diagnose": return DocumentationMode.Diagnose;
            default: return DocumentationMode.None;
        }
    }

    public static LanguageVersion ToLanguageVersion(string? value)
    {
        switch (Normalize(value))
        {
            case "6": return LanguageVersion.CSharp6;
            case "7": return LanguageVersion.CSharp7;
            case "7.1": return LanguageVersion.CSharp7_1;
            case "7.2": return LanguageVersion.CSharp7_2;
            case "7.3": return LanguageVersion.CSharp7_3;
            case "8": return LanguageVersion.CSharp8;
            case "9": return LanguageVersion.CSharp9;
            case "10": return LanguageVersion.CSharp10;
            case "11": return LanguageVersion.CSharp11;
            case "12": return LanguageVersion.CSharp12;
            case "13": return LanguageVersion.CSharp13;
            case "14": return LanguageVersion.CSharp14;
            case "latest": return LanguageVersion.Latest;
            case "preview": return LanguageVersion.Preview;
            default: return LanguageVersion.CSharp7_3;
        }
    }
}
