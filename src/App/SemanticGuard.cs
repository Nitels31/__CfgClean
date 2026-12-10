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
    private static Diagnostic? FirstError(SyntaxTree t, CancellationToken ct)
        => t.GetDiagnostics(ct).FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);

    // Differential semantic guard. The final syntax check cannot see errors such as CS0103
    // (a removed local is still referenced) or CS0131 (a non-variable is assigned). Compile
    // the original and the rewritten tree against the same framework references and reject
    // the output when it introduces one of these errors that the input did not already have.
    private static readonly Lazy<CSharpCompilation?> s_guardBase = new Lazy<CSharpCompilation?>(() =>
    {
        var refs = new List<MetadataReference>();
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            // A small set is enough for the guard: unresolved external types produce the same
            // CS0246/CS0103 diagnostics in the input and the output and cancel out.
            var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "System.Private.CoreLib.dll", "System.Runtime.dll", "netstandard.dll",
                "System.Console.dll", "System.Linq.dll", "System.Collections.dll",
                "System.Collections.Concurrent.dll", "System.Threading.dll",
                "System.Threading.Tasks.dll", "System.Text.RegularExpressions.dll",
                "System.Runtime.Extensions.dll", "System.IO.FileSystem.dll",
                "System.Memory.dll", "System.Runtime.InteropServices.dll",
                "System.Text.Json.dll", "System.Drawing.Primitives.dll",
                "System.Windows.Forms.dll", "System.Drawing.Common.dll",
            };
            foreach (string path in tpa.Split(Path.PathSeparator))
            {
                if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                if (!wanted.Contains(Path.GetFileName(path))) continue;
                try { refs.Add(MetadataReference.CreateFromFile(path)); }
                catch { /* a broken reference only weakens the guard, never the build */ }
            }
        }
        if (refs.Count == 0) return null;
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            allowUnsafe: true, concurrentBuild: false, deterministic: false);
        // The empty base compilation caches the bound reference assemblies. Adding a single
        // syntax tree per check reuses that work instead of rebinding every framework assembly.
        return CSharpCompilation.Create("cfg_guard", Array.Empty<SyntaxTree>(), refs, options);
    });

    private static readonly HashSet<string> SemanticGuardIds = new HashSet<string>(StringComparer.Ordinal)
    {
        "CS0103", // name does not exist in the current context
        "CS0117", // type does not contain a definition for member
        "CS0128", // local is already defined in this scope
        "CS0131", // left-hand side of an assignment must be a variable
        "CS0229", // ambiguity between members
    };

    // "Before" error counts per original-file content hash. Compiling the
    // original is half the guard's cost; projects with many identical files
    // (copied Unity assets, generated duplicates) pay it only once per
    // distinct content. Keys are SHA-256 digests, never the text itself.
    private static readonly ConcurrentDictionary<string, Dictionary<string, int>> s_guardBeforeCache =
        new ConcurrentDictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

    private static bool HasNewSemanticError(SyntaxTree original, SyntaxTree output, CancellationToken ct)
    {
        var baseCompilation = s_guardBase.Value;
        if (baseCompilation == null) return false;

        try
        {
            byte[] hash = System.Security.Cryptography.SHA256.HashData(
                Encoding.Unicode.GetBytes(original.GetText(ct).ToString()));
            string cacheKey = Convert.ToHexString(hash);
            var before = s_guardBeforeCache.GetOrAdd(cacheKey,
                _ => CountGuardedErrors(baseCompilation.AddSyntaxTrees(original), ct));
            var after = CountGuardedErrors(baseCompilation.AddSyntaxTrees(output), ct);
            foreach (var pair in after)
            {
                before.TryGetValue(pair.Key, out int old);
                if (pair.Value > old) return true;
            }
            // Same-ID totals as a backstop: swapping one guarded error for
            // another with the same message must not mask an increase.
            foreach (var pair in after)
            {
                string id = pair.Key;
                int cut = id.IndexOf('|');
                if (cut >= 0) id = id.Substring(0, cut);
                int afterTotal = 0, beforeTotal = 0;
                foreach (var kv in after) if (kv.Key.StartsWith(id + "|", StringComparison.Ordinal)) afterTotal += kv.Value;
                foreach (var kv in before) if (kv.Key.StartsWith(id + "|", StringComparison.Ordinal)) beforeTotal += kv.Value;
                if (afterTotal > beforeTotal) return true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* compilation is a safety net; never turn it into a processing failure */ }
        return false;
    }

    private static Dictionary<string, int> CountGuardedErrors(CSharpCompilation compilation, CancellationToken ct)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var d in compilation.GetDiagnostics(ct))
        {
            if (d.Severity != DiagnosticSeverity.Error) continue;
            if (!SemanticGuardIds.Contains(d.Id)) continue;
            string key = d.Id + "|" + d.GetMessage();
            counts.TryGetValue(key, out int n);
            counts[key] = n + 1;
        }
        return counts;
    }

}
