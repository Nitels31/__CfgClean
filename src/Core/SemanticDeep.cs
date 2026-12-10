// CfgClean v3 - semantic deep clean (optional, RAM-heavy).
//
// The syntactic passes cannot prove much: they do not know types or symbol binding.
// This pass binds the whole file with a Roslyn SemanticModel (the expensive part -
// every identifier is resolved to a symbol, every expression gets a type), and then
// cuts things that are provably dead or redundant:
//   * casts to exactly the expression's own type          ((int)x -> x)
//   * references to const fields of any type -> their constant value (Consts.Answer -> 42)
//   * private methods/fields with zero references in the file, with hard exclusions:
//     Unity lifecycle message names, attributed members, [Serializable] fields,
//     members of partial types, names occurring in string literals (reflection by name).
// In Unity mode member removal is disabled entirely: the engine (and mods) invoke
// members by name - messages, SendMessage/Invoke/coroutines by string, inspector
// UnityEvents - and other parts of a partial type may live in files this per-file
// compilation never sees, so zero references here does not prove a member is dead.
// Everything requires the per-file compilation the semantic guard already builds;
// frameworks references only, so external (Unity) types stay unresolved and any
// transform touching them is skipped (error types are never treated as identical).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class SemanticDeep
{
    // Unity messages are invoked by the engine via reflection by name.
    private static readonly HashSet<string> UnityLifecycleNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "Awake", "Start", "Reset", "OnEnable", "OnDisable", "OnDestroy",
        "FixedUpdate", "Update", "LateUpdate", "OnGUI",
        "OnDrawGizmos", "OnDrawGizmosSelected", "OnPreCull", "OnBecameVisible", "OnBecameInvisible",
        "OnWillRenderObject", "OnRenderObject", "OnPostRender", "OnPreRender", "OnRenderImage",
        "OnAudioFilterRead", "OnParticleCollision", "OnParticleTrigger",
        "OnCollisionEnter", "OnCollisionStay", "OnCollisionExit",
        "OnCollisionEnter2D", "OnCollisionStay2D", "OnCollisionExit2D",
        "OnTriggerEnter", "OnTriggerStay", "OnTriggerExit",
        "OnTriggerEnter2D", "OnTriggerStay2D", "OnTriggerExit2D",
        "OnMouseDown", "OnMouseUp", "OnMouseDrag", "OnMouseEnter", "OnMouseExit", "OnMouseOver",
        "OnControllerColliderHit", "OnJointBreak", "OnJointBreak2D",
        "OnAnimatorMove", "OnAnimatorIK", "OnStateMachineBehaviourUpdated",
        "OnApplicationFocus", "OnApplicationPause", "OnApplicationQuit",
        "OnLevelWasLoaded", "OnValidate", "OnTransformParentChanged", "OnTransformChildrenChanged",
    };

    /// <summary>All switches for one semantic-deep run, in one place
    /// (the old signature had 11 positional parameters).</summary>
    public sealed class Options
    {
        public bool UnityMode;
        // In Unity mode, still remove unused private members - but only under
        // the full protection set (lifecycle names, attributes, YAML/string
        // references collected into ProtectedMembers by the caller).
        public bool UnitySafeDeep;
        public HashSet<string> ProtectedMembers = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> ProtectedTypes = new HashSet<string>(StringComparer.Ordinal);
        public bool HotPathCache;
        public bool HoistInvariants;
        public bool ForeachToFor;
        public bool ReduceAllocations;
        public CancellationToken CancellationToken;
        public Action<Verdict, SyntaxNode>? OnVerdict;
    }

    public static SyntaxTree Transform(SyntaxTree tree, CSharpCompilation baseCompilation, Options options,
                                       out Dictionary<Verdict, int> counts, out bool changed)
    {
        var ct = options.CancellationToken;
        var unityMode = options.UnityMode;
        var protectedMembers = options.ProtectedMembers;
        var protectedTypes = options.ProtectedTypes;
        var onVerdict = options.OnVerdict;
        counts = new Dictionary<Verdict, int>();
        changed = false;

        var compilation = baseCompilation.AddSyntaxTrees(tree);
        compilation.GetDiagnostics(ct); // force full binding of the file; honors ct
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot(ct);

        // Reference counts for every symbol used in this file. Declaration identifiers
        // are tokens, not SimpleNameSyntax nodes, so counts are usages only.
        var usage = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
        void AddUsage(ISymbol sym)
        {
            usage.TryGetValue(sym, out int c);
            usage[sym] = c + 1;
        }
        void CountUsage(ISymbol sym)
        {
            AddUsage(sym);
            // A call to Foo<int>() binds the *constructed* method, while the
            // declaration symbol is the generic definition. Counting only the
            // constructed symbol would mark a used generic member as unused.
            var def = sym.OriginalDefinition;
            if (!ReferenceEquals(def, sym)) AddUsage(def);
        }
        int scannedNames = 0;
        foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>())
        {
            if ((++scannedNames & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            var info = model.GetSymbolInfo(name);
            if (info.Symbol != null) CountUsage(info.Symbol);
            // Failed bindings (e.g. a bogus named argument) still record candidates;
            // counting them keeps members that are referenced by erroneous code.
            foreach (var candidate in info.CandidateSymbols)
                CountUsage(candidate);
        }

        var literalStrings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lit in root.DescendantNodes().OfType<LiteralExpressionSyntax>())
            if (lit.IsKind(SyntaxKind.StringLiteralExpression))
                literalStrings.Add(lit.Token.ValueText);

        // Names mentioned in #if-disabled regions are not bound usages (the
        // region is not compiled with the current preprocessor symbols), but
        // removing the member would break the build that enables the region.
        var disabledNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
            if (trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                foreach (Match m in Regex.Matches(trivia.ToFullString(), "[A-Za-z_][A-Za-z0-9_]*"))
                    disabledNames.Add(m.Value);

        var typeNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            typeNameCounts.TryGetValue(t.Identifier.ValueText, out int c);
            typeNameCounts[t.Identifier.ValueText] = c + 1;
        }

        // Unity: member removal is off unless the caller opted into the
        // protected "safe deep" mode (YAML/string references are merged into
        // ProtectedMembers by the app layer). Casts/consts always apply.
        var remove = new HashSet<SyntaxNode>();
        if (!unityMode || options.UnitySafeDeep)
        foreach (var member in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            if (member is MethodDeclarationSyntax m)
            {
                if (IsRemovableMethod(m, model, usage, literalStrings, disabledNames, typeNameCounts, protectedMembers, protectedTypes))
                    remove.Add(m);
            }
            else if (member is FieldDeclarationSyntax f)
            {
                if (IsRemovableField(f, model, usage, literalStrings, disabledNames, typeNameCounts, protectedMembers, protectedTypes))
                    remove.Add(f);
            }
        }

        var rw = new SemanticDeepRewriter(model, remove, onVerdict, counts,
                                          options.HotPathCache, options.HoistInvariants,
                                          options.ForeachToFor, options.ReduceAllocations);
        var newRoot = rw.Visit(root);
        changed = rw.Changed;
        return changed && newRoot != null ? tree.WithRootAndOptions(newRoot, tree.Options) : tree;
    }

    private static bool ContainingTypeIsRemovableContext(TypeDeclarationSyntax type,
                                                         Dictionary<string, int> typeNameCounts)
    {
        if (type.Modifiers.Any(SyntaxKind.PartialKeyword)) return false;
        return !typeNameCounts.TryGetValue(type.Identifier.ValueText, out int tc) || tc == 1;
    }

    private static bool IsRemovableMethod(MethodDeclarationSyntax m, SemanticModel model,
                                          Dictionary<ISymbol, int> usage,
                                          HashSet<string> literalStrings,
                                          HashSet<string> disabledNames,
                                          Dictionary<string, int> typeNameCounts,
                                          HashSet<string> protectedMembers, HashSet<string> protectedTypes)
    {
        if (m.AttributeLists.Count != 0 || m.ContainsDirectives) return false;
        string name = m.Identifier.ValueText;
        if (disabledNames.Contains(name)) return false;
        if (UnityLifecycleNames.Contains(name)) return false;
        if (protectedMembers.Contains(name)) return false;
        if (literalStrings.Contains(name)) return false;
        if (!(m.Parent is TypeDeclarationSyntax type)) return false;
        if (protectedTypes.Contains(type.Identifier.ValueText)) return false;
        if (!ContainingTypeIsRemovableContext(type, typeNameCounts)) return false;
        if (!(model.GetDeclaredSymbol(m) is IMethodSymbol sym)) return false;
        if (!HasPrivateAccessibility(m.Modifiers, type)) return false;
        if (sym.MethodKind != MethodKind.Ordinary) return false; // excludes constructors/destructors/operators
        if (sym.IsVirtual || sym.IsAbstract || sym.IsOverride || sym.OverriddenMethod != null) return false;
        if (sym.ExplicitInterfaceImplementations.Length != 0) return false;
        if (sym.ContainingType == null || sym.ContainingType.TypeKind == TypeKind.Interface) return false;
        return !usage.ContainsKey(sym);
    }

    private static bool IsRemovableField(FieldDeclarationSyntax f, SemanticModel model,
                                         Dictionary<ISymbol, int> usage,
                                         HashSet<string> literalStrings,
                                         HashSet<string> disabledNames,
                                         Dictionary<string, int> typeNameCounts,
                                         HashSet<string> protectedMembers, HashSet<string> protectedTypes)
    {
        if (f.AttributeLists.Count != 0 || f.ContainsDirectives) return false;
        if (f.Declaration.Variables.Count != 1) return false;
        if (!(f.Parent is TypeDeclarationSyntax type)) return false;
        if (protectedTypes.Contains(type.Identifier.ValueText)) return false;
        if (!ContainingTypeIsRemovableContext(type, typeNameCounts)) return false;
        if (HasSerializableAttribute(type)) return false;

        var declarator = f.Declaration.Variables[0];
        string name = declarator.Identifier.ValueText;
        if (disabledNames.Contains(name)) return false;
        if (protectedMembers.Contains(name)) return false;
        if (literalStrings.Contains(name)) return false;
        if (!(model.GetDeclaredSymbol(declarator) is IFieldSymbol sym)) return false;
        if (!HasPrivateAccessibility(f.Modifiers, type)) return false;
        if (sym.IsConst || sym.AssociatedSymbol != null) return false;
        // Removing the declaration also removes its initializer: only allow it when
        // the initializer is constant (no observable side effects).
        if (declarator.Initializer != null && !model.GetConstantValue(declarator.Initializer.Value).HasValue)
            return false;
        return !usage.ContainsKey(sym);
    }

    // Explicit private, or implicit (no accessibility modifier): private in classes
    // and structs, public in interfaces.
    private static bool HasPrivateAccessibility(SyntaxTokenList modifiers, TypeDeclarationSyntax parentType)
    {
        bool anyAccess = modifiers.Any(k => k.IsKind(SyntaxKind.PrivateKeyword) ||
                                            k.IsKind(SyntaxKind.PublicKeyword) ||
                                            k.IsKind(SyntaxKind.ProtectedKeyword) ||
                                            k.IsKind(SyntaxKind.InternalKeyword));
        if (anyAccess) return modifiers.Any(SyntaxKind.PrivateKeyword);
        return !(parentType is InterfaceDeclarationSyntax);
    }

    private static bool HasSerializableAttribute(TypeDeclarationSyntax type)
    {
        foreach (var list in type.AttributeLists)
            foreach (var attr in list.Attributes)
                if (attr.Name.ToString().Contains("Serializable")) return true;
        return false;
    }

    private sealed class SemanticDeepRewriter : CSharpSyntaxRewriter
    {
        private readonly SemanticModel _model;
        private readonly HashSet<SyntaxNode> _remove;
        private readonly Action<Verdict, SyntaxNode>? _onVerdict;
        private readonly Dictionary<Verdict, int> _counts;
        private readonly bool _hotCacheEnabled;
        private readonly bool _hoistEnabled;
        private readonly bool _foreachForEnabled;
        private readonly bool _reduceAllocEnabled;
        private readonly Stack<Dictionary<string, string>> _hotScopes = new Stack<Dictionary<string, string>>();
        private int _lambdaDepth;

        public bool Changed { get; private set; }

        internal SemanticDeepRewriter(SemanticModel model, HashSet<SyntaxNode> remove,
                                      Action<Verdict, SyntaxNode>? onVerdict,
                                      Dictionary<Verdict, int> counts,
                                      bool hotCache, bool hoistInvariants, bool foreachToFor, bool reduceAllocations)
        {
            _model = model;
            _remove = remove;
            _onVerdict = onVerdict;
            _counts = counts;
            _hotCacheEnabled = hotCache;
            _hoistEnabled = hoistInvariants;
            _foreachForEnabled = foreachToFor;
            _reduceAllocEnabled = reduceAllocations;
        }

        private void Bump(Verdict v, SyntaxNode n)
        {
            _counts.TryGetValue(v, out int c);
            _counts[v] = c + 1;
            _onVerdict?.Invoke(v, n);
            Changed = true;
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (_remove.Contains(node))
            {
                Bump(Verdict.SafeUnusedMember, node);
                return null;
            }
            return base.VisitMethodDeclaration(node);
        }

        public override SyntaxNode? VisitFieldDeclaration(FieldDeclarationSyntax node)
        {
            if (_remove.Contains(node))
            {
                Bump(Verdict.SafeUnusedMember, node);
                return null;
            }
            return base.VisitFieldDeclaration(node);
        }

        // Blocks are visited statement by statement so the hot-path cache and loop
        // hoisting see straight-line code in document order.
        public override SyntaxNode? VisitBlock(BlockSyntax node)
        {
            _hotScopes.Push(new Dictionary<string, string>(StringComparer.Ordinal));
            try
            {
                var stmts = new List<StatementSyntax>(node.Statements.Count);
                foreach (var stmt in node.Statements)
                {
                    var visited = (StatementSyntax)Visit(stmt)!;
                    if (_hoistEnabled && visited is ForStatementSyntax loop)
                    {
                        var decls = TryHoistFromLoop(stmt as ForStatementSyntax, loop, out var newLoop);
                        foreach (var d in decls)
                        {
                            stmts.Add(d);
                            UpdateHotCache(d);
                        }
                        visited = newLoop;
                    }
                    stmts.Add(visited);
                    UpdateHotCache(visited);
                }
                return node.WithStatements(SyntaxFactory.List(stmts));
            }
            finally
            {
                _hotScopes.Pop();
            }
        }

        public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node)
        {
            _lambdaDepth++;
            try { return base.VisitAnonymousMethodExpression(node); }
            finally { _lambdaDepth--; }
        }

        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
        {
            _lambdaDepth++;
            try { return base.VisitSimpleLambdaExpression(node); }
            finally { _lambdaDepth--; }
        }

        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
        {
            _lambdaDepth++;
            try { return base.VisitParenthesizedLambdaExpression(node); }
            finally { _lambdaDepth--; }
        }

        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
        {
            _lambdaDepth++;
            try { return base.VisitLocalFunctionStatement(node); }
            finally { _lambdaDepth--; }
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            if (TryHotCacheReplacement(node, out var cached))
                return cached;
            var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if (_reduceAllocEnabled && TryReduceAllocation(node, visited, out var reduced))
                return reduced;
            return visited;
        }

        private void UpdateHotCache(StatementSyntax stmt)
        {
            if (!_hotCacheEnabled || _hotScopes.Count == 0) return;
            var scope = _hotScopes.Peek();

            // Populate from a declaration whose initializer is exactly an expensive expression.
            if (stmt is LocalDeclarationStatementSyntax ld && ld.Declaration.Variables.Count == 1)
            {
                var v = ld.Declaration.Variables[0];
                if (v.Initializer != null && IsExpensiveExpression(v.Initializer.Value, out string key))
                {
                    scope[key] = v.Identifier.ValueText;
                    return;
                }
            }

            // Conservative invalidation: any other invocation may mutate/destroy the
            // underlying object, so cached references are dropped after such a statement.
            // A call in a nested block can mutate objects cached by an outer
            // block, so every live scope is cleared, not only the innermost one.
            if (stmt.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any())
            {
                foreach (var sc in _hotScopes) sc.Clear();
                return;
            }

            foreach (var assign in stmt.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (!(assign.Left is IdentifierNameSyntax idn)) continue;
                var deadKeys = scope.Where(kv => kv.Value == idn.Identifier.ValueText ||
                                                 KeyContainsIdentifier(kv.Key, idn.Identifier.ValueText))
                                    .Select(kv => kv.Key).ToList();
                foreach (string k in deadKeys) scope.Remove(k);
            }
        }

        private static bool KeyContainsIdentifier(string key, string name)
        {
            int i = 0;
            while (i < key.Length)
            {
                if (!(char.IsLetter(key[i]) || key[i] == '_')) { i++; continue; }
                int j = i + 1;
                while (j < key.Length && (char.IsLetterOrDigit(key[j]) || key[j] == '_')) j++;
                if (key.Substring(i, j - i) == name) return true;
                i = j;
            }
            return false;
        }

        private bool TryHotCacheReplacement(ExpressionSyntax expr, out ExpressionSyntax replacement)
        {
            replacement = null!;
            if (!_hotCacheEnabled || _lambdaDepth > 0 || _hotScopes.Count == 0) return false;
            if (!IsExpensiveExpression(expr, out string key)) return false;
            // Replacing the invocation drops its arguments entirely; only do
            // that when they are plain literals or identifier reads.
            var core = ConstEval.Unparen(expr);
            if (core is CastExpressionSyntax cast) core = ConstEval.Unparen(cast.Expression);
            if (core is InvocationExpressionSyntax inv)
                foreach (var a in inv.ArgumentList.Arguments)
                {
                    var arg = ConstEval.Unparen(a.Expression);
                    if (!(arg is LiteralExpressionSyntax || arg is IdentifierNameSyntax)) return false;
                }
            foreach (var scope in _hotScopes)
            {
                if (scope.TryGetValue(key, out string? varName) && varName != null)
                {
                    Bump(Verdict.SafeHotCache, expr);
                    replacement = SyntaxFactory.IdentifierName(varName).WithTriviaFrom(expr);
                    return true;
                }
            }
            return false;
        }

        private static bool IsExpensiveExpression(ExpressionSyntax expr, out string key)
        {
            key = "";
            var e = ConstEval.Unparen(expr);
            if (e is CastExpressionSyntax cast) e = ConstEval.Unparen(cast.Expression);
            bool match;
            if (e is MemberAccessExpressionSyntax ma)
            {
                string n = ma.Name.Identifier.ValueText;
                match = n == "transform" || n == "gameObject" ||
                        (n == "main" && ma.Expression is IdentifierNameSyntax id && id.Identifier.ValueText == "Camera");
            }
            else if (e is IdentifierNameSyntax idn)
            {
                match = idn.Identifier.ValueText == "transform" || idn.Identifier.ValueText == "gameObject";
            }
            else if (e is InvocationExpressionSyntax inv)
            {
                string m = InvocationName(inv);
                match = m.StartsWith("GetComponent", StringComparison.Ordinal) ||
                        m == "FindObjectOfType" || m == "FindObjectsOfType" ||
                        m == "Find" || m == "FindWithTag" || m == "FindGameObjectsWithTag";
            }
            else match = false;
            if (!match) return false;
            key = expr.WithoutTrivia().ToString();
            return true;
        }

        private static string InvocationName(InvocationExpressionSyntax inv)
        {
            if (inv.Expression is IdentifierNameSyntax id) return id.Identifier.ValueText;
            if (inv.Expression is MemberAccessExpressionSyntax ma2) return ma2.Name.Identifier.ValueText;
            return "";
        }

        private bool TryReduceAllocation(InvocationExpressionSyntax original, InvocationExpressionSyntax visited,
                                         out ExpressionSyntax reduced)
        {
            reduced = null!;
            if (!(original.Expression is MemberAccessExpressionSyntax ma)) return false;
            string method = ma.Name.Identifier.ValueText;

            if (original.ArgumentList.Arguments.Count == 0)
            {
                if (method == "Count")
                {
                    var receiverType = _model.GetTypeInfo(ma.Expression).Type;
                    if (receiverType != null && receiverType.GetMembers("Count").OfType<IPropertySymbol>().Any())
                    {
                        Bump(Verdict.SafeAllocReduce, original);
                        reduced = visited.Expression.WithTriviaFrom(original);
                        return true;
                    }
                }
                if (method == "ToString")
                {
                    var receiverType = _model.GetTypeInfo(ma.Expression).Type;
                    if (receiverType != null && receiverType.SpecialType == SpecialType.System_String)
                    {
                        Bump(Verdict.SafeAllocReduce, original);
                        reduced = ((MemberAccessExpressionSyntax)visited.Expression).Expression.WithTriviaFrom(original);
                        return true;
                    }
                }
                return false;
            }

            // string.Format("{0}", value) -> value.ToString() for non-nullable values
            // (a params-array allocation and format machinery avoided; null would print
            // empty in Format but throw in ToString, hence the value-type restriction).
            if (method == "Format" && original.ArgumentList.Arguments.Count == 2)
            {
                var typeSym = _model.GetSymbolInfo(ma.Expression).Symbol as INamedTypeSymbol;
                if (typeSym == null || typeSym.SpecialType != SpecialType.System_String) return false;
                var first = original.ArgumentList.Arguments[0].Expression;
                if (!(first is LiteralExpressionSyntax lit) ||
                    !lit.IsKind(SyntaxKind.StringLiteralExpression) || lit.Token.ValueText != "{0}") return false;
                var argType = _model.GetTypeInfo(original.ArgumentList.Arguments[1].Expression).Type;
                if (argType == null || !argType.IsValueType) return false;
                if (argType is INamedTypeSymbol nt && nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return false;
                var argVisited = visited.ArgumentList.Arguments[1].Expression;
                if (!IsPrimaryForMemberAccess(argVisited)) return false;
                Bump(Verdict.SafeAllocReduce, original);
                reduced = SyntaxFactory.InvocationExpression(
                    SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                        argVisited, SyntaxFactory.IdentifierName("ToString")),
                    SyntaxFactory.ArgumentList()).WithTriviaFrom(original);
                return true;
            }
            return false;
        }

        private static bool IsPrimaryForMemberAccess(ExpressionSyntax e)
            => e is IdentifierNameSyntax || e is MemberAccessExpressionSyntax || e is InvocationExpressionSyntax ||
               e is ElementAccessExpressionSyntax || e is LiteralExpressionSyntax || e is ParenthesizedExpressionSyntax ||
               e is ThisExpressionSyntax || e is BaseExpressionSyntax;

        private List<LocalDeclarationStatementSyntax> TryHoistFromLoop(
            ForStatementSyntax? original, ForStatementSyntax visited, out ForStatementSyntax resultLoop)
        {
            resultLoop = visited;
            var decls = new List<LocalDeclarationStatementSyntax>();
            if (original == null) return decls;
            if (original.DescendantNodes().OfType<LabeledStatementSyntax>().Any()) return decls;
            // Any invocation in the loop (condition, body or incrementors) may
            // mutate the fields/objects being read, which would make a hoisted
            // copy stale. Only syntactic assignments are tracked below, so be
            // conservative: no calls, no hoisting.
            if (original.DescendantNodes().OfType<InvocationExpressionSyntax>().Any()) return decls;

            var bodyStmts = original.Statement is BlockSyntax ob
                ? ob.Statements
                : SyntaxFactory.SingletonList<StatementSyntax>(original.Statement);

            var assigned = new HashSet<string>(StringComparer.Ordinal);
            void AddRootName(ExpressionSyntax? e)
            {
                while (e is MemberAccessExpressionSyntax ma) e = ma.Expression;
                if (e is IdentifierNameSyntax idn) assigned.Add(idn.Identifier.ValueText);
            }
            foreach (var n in original.DescendantNodes())
            {
                switch (n)
                {
                    case AssignmentExpressionSyntax a:
                        AddRootName(a.Left);
                        break;
                    case PrefixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PreIncrementExpression) || p.IsKind(SyntaxKind.PreDecrementExpression):
                        AddRootName(p.Operand);
                        break;
                    case PostfixUnaryExpressionSyntax pu when pu.IsKind(SyntaxKind.PostIncrementExpression) || pu.IsKind(SyntaxKind.PostDecrementExpression):
                        AddRootName(pu.Operand);
                        break;
                    case VariableDeclaratorSyntax vd:
                        assigned.Add(vd.Identifier.ValueText);
                        break;
                    case ForEachStatementSyntax fe:
                        assigned.Add(fe.Identifier.ValueText);
                        break;
                    case ArgumentSyntax arg when !arg.RefKindKeyword.IsKind(SyntaxKind.None) &&
                                                 arg.Expression is IdentifierNameSyntax aid:
                        assigned.Add(aid.Identifier.ValueText);
                        break;
                }
            }

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var firstExpr = new Dictionary<string, MemberAccessExpressionSyntax>(StringComparer.Ordinal);
            foreach (var stmt in bodyStmts)
            {
                foreach (var ma in stmt.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>())
                {
                    string key = ma.WithoutTrivia().ToString();
                    counts.TryGetValue(key, out int c);
                    counts[key] = c + 1;
                    if (!firstExpr.ContainsKey(key)) firstExpr[key] = ma;
                }
            }

            var usedNames = new HashSet<string>(
                original.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Select(x => x.Identifier.ValueText),
                StringComparer.Ordinal);
            if (original.Parent is BlockSyntax parentBlock)
                foreach (var vd in parentBlock.DescendantNodes().OfType<VariableDeclaratorSyntax>())
                    usedNames.Add(vd.Identifier.ValueText);

            var hoists = new List<(string Key, string Var, TypeSyntax Type, ExpressionSyntax Expr)>();
            foreach (var cand in counts.Where(kv => kv.Value >= 2)
                                       .OrderByDescending(kv => kv.Value)
                                       .ThenByDescending(kv => kv.Key.Length))
            {
                var expr = firstExpr[cand.Key];
                bool bad = expr.DescendantNodesAndSelf().Any(n =>
                    n is InvocationExpressionSyntax || n is AssignmentExpressionSyntax ||
                    n is AnonymousFunctionExpressionSyntax || n is ObjectCreationExpressionSyntax ||
                    n is ConditionalAccessExpressionSyntax || n is ElementAccessExpressionSyntax ||
                    n is PostfixUnaryExpressionSyntax ||
                    (n is PrefixUnaryExpressionSyntax pu2 && (pu2.IsKind(SyntaxKind.PreIncrementExpression) || pu2.IsKind(SyntaxKind.PreDecrementExpression))));
                if (bad) continue;

                var idNames = new HashSet<string>(
                    expr.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Select(x => x.Identifier.ValueText),
                    StringComparer.Ordinal);
                if (idNames.Any(assigned.Contains)) continue;

                foreach (var simple in expr.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
                {
                    var sym = _model.GetSymbolInfo(simple).Symbol;
                    if (sym is IPropertySymbol prop && prop.Name != "Count" && prop.Name != "Length") { bad = true; break; }
                    if (sym == null) { bad = true; break; }
                    if (!(sym is ILocalSymbol || sym is IParameterSymbol || sym is IFieldSymbol || sym is INamedTypeSymbol ||
                          (sym is IPropertySymbol prop2 && (prop2.Name == "Count" || prop2.Name == "Length"))))
                    {
                        bad = true;
                        break;
                    }
                }
                if (bad) continue;

                var typeSym = _model.GetTypeInfo(expr).Type;
                if (typeSym == null || typeSym.TypeKind == TypeKind.Error) continue;
                TypeSyntax typeSyntax;
                try { typeSyntax = SyntaxFactory.ParseTypeName(typeSym.ToDisplayString()); }
                catch { continue; }

                string varName;
                int suffix = 1;
                do { varName = "__inv" + suffix++; } while (usedNames.Contains(varName));
                usedNames.Add(varName);
                hoists.Add((cand.Key, varName, typeSyntax, expr));
            }
            if (hoists.Count == 0) return decls;

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var h in hoists) map[h.Key] = h.Var;
            var replaced = (ForStatementSyntax)new HoistReplacer(map).Visit(visited)!;

            var lead = visited.GetLeadingTrivia();
            var loopLead = lead.Count > 0 && lead[lead.Count - 1].IsKind(SyntaxKind.WhitespaceTrivia)
                ? SyntaxFactory.TriviaList(lead[lead.Count - 1])
                : SyntaxFactory.TriviaList(SyntaxFactory.Space);
            resultLoop = replaced.WithLeadingTrivia(loopLead);

            for (int i = 0; i < hoists.Count; i++)
            {
                var h = hoists[i];
                var decl = SyntaxFactory.LocalDeclarationStatement(
                    SyntaxFactory.VariableDeclaration(h.Type,
                        SyntaxFactory.SeparatedList(new[]
                        {
                            SyntaxFactory.VariableDeclarator(SyntaxFactory.Identifier(h.Var), null,
                                SyntaxFactory.EqualsValueClause(h.Expr)),
                        })));
                decls.Add(decl.WithLeadingTrivia(i == 0 ? lead : loopLead));
                Bump(Verdict.SafeHoist, h.Expr);
            }
            return decls;
        }

        private bool TryAnalyzeForeach(ForEachStatementSyntax node, out string countMember,
                                       out string elementTypeDisplay, out string indexName)
        {
            countMember = "";
            elementTypeDisplay = "";
            indexName = "";
            if (!(node.Expression is IdentifierNameSyntax collId)) return false;
            var sym = _model.GetSymbolInfo(collId).Symbol;
            if (sym is IFieldSymbol constField && constField.IsConst) return false;
            if (!(sym is ILocalSymbol || sym is IParameterSymbol || sym is IFieldSymbol)) return false;
            var collType = _model.GetTypeInfo(node.Expression).Type;
            if (collType == null || collType.TypeKind == TypeKind.Error) return false;
            string collName = collId.Identifier.ValueText;

            ITypeSymbol elementType;
            if (collType is IArrayTypeSymbol arr)
            {
                countMember = "Length";
                elementType = arr.ElementType;
            }
            else if (collType.SpecialType == SpecialType.System_String)
            {
                countMember = "Length";
                elementType = _model.Compilation.GetSpecialType(SpecialType.System_Char);
            }
            else if (collType is INamedTypeSymbol named && named.TypeArguments.Length == 1 &&
                     (named.Name == "List" || named.Interfaces.Any(i => i.Name == "IList")))
            {
                countMember = "Count";
                elementType = named.TypeArguments[0];
                // The generated loop reads `coll.Count`; require an accessible
                // instance Count property on the declared type itself (an
                // explicit IList<T> implementation would not be reachable).
                if (!collType.GetMembers("Count").OfType<IPropertySymbol>().Any(p => !p.IsStatic)) return false;
            }
            else return false;
            elementTypeDisplay = elementType.ToDisplayString();

            foreach (var n in node.Statement.DescendantNodesAndSelf())
            {
                if (n is AssignmentExpressionSyntax a)
                {
                    ExpressionSyntax left = a.Left;
                    while (left is MemberAccessExpressionSyntax ma) left = ma.Expression;
                    if (left is IdentifierNameSyntax lid && lid.Identifier.ValueText == collName) return false;
                }
                else if (n is InvocationExpressionSyntax inv &&
                         inv.Expression is MemberAccessExpressionSyntax ima)
                {
                    ExpressionSyntax root = ima.Expression;
                    while (root is MemberAccessExpressionSyntax rma) root = rma.Expression;
                    if (root is IdentifierNameSyntax rid && rid.Identifier.ValueText == collName) return false;
                }
                else if (n is ArgumentSyntax arg &&
                         arg.Expression is IdentifierNameSyntax aid && aid.Identifier.ValueText == collName)
                {
                    // Passing the collection to a method may mutate it; a
                    // foreach would throw on version change, an indexed for
                    // would silently observe the mutation. Keep the foreach.
                    return false;
                }
                else if (n is PrefixUnaryExpressionSyntax p &&
                         (p.IsKind(SyntaxKind.PreIncrementExpression) || p.IsKind(SyntaxKind.PreDecrementExpression)) &&
                         p.Operand is IdentifierNameSyntax pid && pid.Identifier.ValueText == collName) return false;
                else if (n is PostfixUnaryExpressionSyntax pu &&
                         (pu.IsKind(SyntaxKind.PostIncrementExpression) || pu.IsKind(SyntaxKind.PostDecrementExpression)) &&
                         pu.Operand is IdentifierNameSyntax pid2 && pid2.Identifier.ValueText == collName) return false;
            }

            var usedIds = new HashSet<string>(
                node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Select(x => x.Identifier.ValueText),
                StringComparer.Ordinal);
            usedIds.Add(node.Identifier.ValueText);
            usedIds.Add(collName);
            foreach (string candidate in new[] { "__i", "__index", "__idx", "__k" })
            {
                if (!usedIds.Contains(candidate))
                {
                    indexName = candidate;
                    break;
                }
            }
            return indexName.Length > 0;
        }

        public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
        {
            if (!_foreachForEnabled ||
                !TryAnalyzeForeach(node, out string countMember, out string elementTypeDisplay, out string indexName))
                return base.VisitForEachStatement(node);
            var visited = (ForEachStatementSyntax)base.VisitForEachStatement(node)!;
            var built = BuildForFromForeach(visited, countMember, elementTypeDisplay, indexName);
            if (built == null) return visited;
            Bump(Verdict.SafeForeachFor, node);
            return built;
        }

        private static ForStatementSyntax? BuildForFromForeach(ForEachStatementSyntax visited, string countMember,
                                                        string elementTypeDisplay, string indexName)
        {
            if (!(visited.Expression is IdentifierNameSyntax collId)) return null;
            string collName = collId.Identifier.ValueText;
            bool useVar = visited.Type is IdentifierNameSyntax tid && tid.Identifier.ValueText == "var";
            TypeSyntax declType = useVar ? SyntaxFactory.ParseTypeName(elementTypeDisplay) : visited.Type;

            var declStmt = SyntaxFactory.LocalDeclarationStatement(
                SyntaxFactory.VariableDeclaration(declType,
                    SyntaxFactory.SeparatedList(new[]
                    {
                        SyntaxFactory.VariableDeclarator(visited.Identifier, null,
                            SyntaxFactory.EqualsValueClause(
                                SyntaxFactory.ElementAccessExpression(
                                    (ExpressionSyntax)visited.Expression,
                                    SyntaxFactory.BracketedArgumentList(
                                        SyntaxFactory.SingletonSeparatedList<ArgumentSyntax>(
                                            SyntaxFactory.Argument(SyntaxFactory.IdentifierName(indexName))))))),
                    })));

            StatementSyntax body;
            if (visited.Statement is BlockSyntax blk)
            {
                var stmts = new List<StatementSyntax> { declStmt };
                stmts.AddRange(blk.Statements);
                body = blk.WithStatements(SyntaxFactory.List(stmts));
            }
            else
            {
                body = SyntaxFactory.Block(declStmt, visited.Statement);
            }

            var countAccess = SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.IdentifierName(collName),
                SyntaxFactory.IdentifierName(countMember));
            var condition = SyntaxFactory.BinaryExpression(
                SyntaxKind.LessThanExpression, SyntaxFactory.IdentifierName(indexName), countAccess);
            var incrementor = SyntaxFactory.PostfixUnaryExpression(
                SyntaxKind.PostIncrementExpression, SyntaxFactory.IdentifierName(indexName));
            var declaration = SyntaxFactory.VariableDeclaration(
                SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.IntKeyword)),
                SyntaxFactory.SeparatedList(new[]
                {
                    SyntaxFactory.VariableDeclarator(SyntaxFactory.Identifier(indexName), null,
                        SyntaxFactory.EqualsValueClause(
                            SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0)))),
                }));

            var forStmt = SyntaxFactory.ForStatement(declaration, SyntaxFactory.SeparatedList<ExpressionSyntax>(), condition,
                SyntaxFactory.SeparatedList(new ExpressionSyntax[] { incrementor }), body);
            return forStmt.WithTriviaFrom(visited);
        }

        private sealed class HoistReplacer : CSharpSyntaxRewriter
        {
            private readonly Dictionary<string, string> _map;

            internal HoistReplacer(Dictionary<string, string> map) { _map = map; }

            public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
            {
                string key = node.WithoutTrivia().ToString();
                if (_map.TryGetValue(key, out string? varName) && varName != null)
                    return SyntaxFactory.IdentifierName(varName).WithTriviaFrom(node);
                return base.VisitMemberAccessExpression(node);
            }
        }

        public override SyntaxNode? VisitCastExpression(CastExpressionSyntax node)
        {
            // TypeInfo.Type of the cast is its target type; ConvertedType is the
            // context's converted type (e.g. binary promotion to int) and must not
            // be compared against the inner type - that would wrongly drop a
            // truncating cast like (byte)intValue.
            var castInfo = _model.GetTypeInfo(node);
            var innerInfo = _model.GetTypeInfo(node.Expression);
            bool remove = castInfo.Type != null && innerInfo.Type != null &&
                          castInfo.Type.TypeKind != TypeKind.Error &&
                          innerInfo.Type.TypeKind != TypeKind.Error &&
                          SymbolEqualityComparer.Default.Equals(castInfo.Type, innerInfo.Type);
            var visited = base.VisitCastExpression(node) as CastExpressionSyntax;
            if (!remove || visited == null) return visited;
            Bump(Verdict.SafeRedundantCast, node);
            return visited.Expression.WithTriviaFrom(node);
        }

        public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            if (TryHotCacheReplacement(node, out var cachedAccess))
                return cachedAccess;
            if (TryConstantLiteral(node, out var literal))
            {
                Bump(Verdict.SafeSemanticConst, node);
                return literal.WithTriviaFrom(node);
            }
            return base.VisitMemberAccessExpression(node);
        }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            // The Name part of a member access is handled by VisitMemberAccessExpression.
            if (node.Parent is MemberAccessExpressionSyntax ma && ma.Name == node)
                return base.VisitIdentifierName(node);
            if (node.Parent is QualifiedNameSyntax qn && qn.Right == node)
                return base.VisitIdentifierName(node);
            if (TryHotCacheReplacement(node, out var cachedId))
                return cachedId;
            if (TryConstantLiteral(node, out var literal))
            {
                Bump(Verdict.SafeSemanticConst, node);
                return literal.WithTriviaFrom(node);
            }
            return base.VisitIdentifierName(node);
        }

        private bool TryConstantLiteral(ExpressionSyntax expr, out ExpressionSyntax literal)
        {
            literal = null!;
            var symbol = _model.GetSymbolInfo(expr).Symbol;
            if (!(symbol is IFieldSymbol field) || !field.IsConst) return false;
            if (field.Type != null && field.Type.TypeKind == TypeKind.Enum) return false;
            var cv = _model.GetConstantValue(expr);
            if (!cv.HasValue || cv.Value == null) return false;
            var created = LiteralFromValue(cv.Value);
            if (created == null) return false;
            literal = created;
            return true;
        }

        private static LiteralExpressionSyntax? LiteralFromValue(object value)
        {
            switch (value)
            {
                case bool b:
                    return SyntaxFactory.LiteralExpression(
                        b ? SyntaxKind.TrueLiteralExpression : SyntaxKind.FalseLiteralExpression);
                case int i:
                    return SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(i));
                // uint/long/ulong intentionally skipped: their literal text has no suffix,
                // so the literal's natural type would differ from the field type and could
                // change overload resolution at the use site.
                case float f:
                    return float.IsNaN(f) || float.IsInfinity(f) ? null :
                        SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(f));
                case double db:
                    return double.IsNaN(db) || double.IsInfinity(db) ? null :
                        SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(db));
                case string s:
                    return SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(s));
                case char ch:
                    return SyntaxFactory.LiteralExpression(SyntaxKind.CharacterLiteralExpression, SyntaxFactory.Literal(ch));
                default: return null;
            }
        }
    }
}
