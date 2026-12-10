// Low-risk readability cleanup: redundant this., else-after-exit, trailing jumps,
// single-pass while(true), simple goto/label cleanup and boolean return folding.
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal sealed partial class CfgRewriter
{
    private readonly Dictionary<SyntaxNode, HashSet<string>> _scopeNames =
        new Dictionary<SyntaxNode, HashSet<string>>();

    // ================================================================== this. removal
    public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        var visited = (MemberAccessExpressionSyntax)base.VisitMemberAccessExpression(node)!;
        if (!_thisRemoval) return visited;
        if (!visited.IsKind(SyntaxKind.SimpleMemberAccessExpression)) return visited;
        if (!(visited.Expression is ThisExpressionSyntax)) return visited;
        if (!(visited.Name is IdentifierNameSyntax name)) return visited;
        if (visited.ContainsDirectives) return visited;

        var member = EnclosingValueScope(visited);
        if (member == null) return visited;

        if (!_scopeNames.TryGetValue(member, out var names))
        {
            names = CollectScopeNames(member);
            _scopeNames[member] = names;
        }
        if (names.Contains(name.Identifier.ValueText)) return visited;

        // this.ExtensionMethod() may resolve to an extension method; without a receiver the
        // call would no longer bind. Only drop the qualifier for invocations that are known
        // members of the enclosing type (inherited members keep it, conservatively).
        if (visited.Parent is InvocationExpressionSyntax invocation &&
            ReferenceEquals(invocation.Expression, visited) &&
            !DeclaredInEnclosingType(visited, name.Identifier.ValueText))
            return visited;

        Bump(Verdict.SafeThisRemoval, visited);
        Changed = true;
        return name.WithTriviaFrom(visited);
    }

    private static bool DeclaredInEnclosingType(SyntaxNode node, string name)
    {
        for (SyntaxNode? p = node.Parent; p != null; p = p.Parent)
        {
            if (!(p is TypeDeclarationSyntax type)) continue;
            foreach (var member in type.Members)
            {
                switch (member)
                {
                    case MethodDeclarationSyntax m when m.Identifier.ValueText == name:
                    case PropertyDeclarationSyntax pr when pr.Identifier.ValueText == name:
                    case EventDeclarationSyntax ev when ev.Identifier.ValueText == name:
                        return true;
                    case FieldDeclarationSyntax f when f.Declaration.Variables.Any(v => v.Identifier.ValueText == name):
                    case EventFieldDeclarationSyntax ef when ef.Declaration.Variables.Any(v => v.Identifier.ValueText == name):
                        return true;
                }
            }
            return false;
        }
        return false;
    }

    private static SyntaxNode? EnclosingValueScope(SyntaxNode node)
    {
        for (SyntaxNode? p = node.Parent; p != null; p = p.Parent)
        {
            if (p is BaseMethodDeclarationSyntax || p is AccessorDeclarationSyntax ||
                p is LocalFunctionStatementSyntax || p is AnonymousFunctionExpressionSyntax)
                return p;
            if (p is BaseTypeDeclarationSyntax) return null;
        }
        return null;
    }

    // Conservative: any local, parameter or pattern variable anywhere in the member with the
    // same name keeps the qualifier. This cannot remove a needed this., it only keeps some.
    private static HashSet<string> CollectScopeNames(SyntaxNode member)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in member.DescendantNodes())
        {
            switch (n)
            {
                case ParameterSyntax p:
                    names.Add(p.Identifier.ValueText);
                    break;
                case VariableDeclaratorSyntax v:
                    names.Add(v.Identifier.ValueText);
                    break;
                case ForEachStatementSyntax fe:
                    names.Add(fe.Identifier.ValueText);
                    break;
                case CatchDeclarationSyntax cd:
                    if (cd.Identifier.ValueText.Length > 0) names.Add(cd.Identifier.ValueText);
                    break;
                case SingleVariableDesignationSyntax sd:
                    names.Add(sd.Identifier.ValueText);
                    break;
                case FromClauseSyntax fc:
                    names.Add(fc.Identifier.ValueText);
                    break;
                case JoinClauseSyntax jc:
                    names.Add(jc.Identifier.ValueText);
                    break;
                case LetClauseSyntax lc:
                    names.Add(lc.Identifier.ValueText);
                    break;
            }
        }
        return names;
    }

    // ================================================================== boolean expressions
    public override SyntaxNode? VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
    {
        var visited = (PrefixUnaryExpressionSyntax)base.VisitPrefixUnaryExpression(node)!;
        if (!_boolFold || visited.ContainsDirectives) return visited;
        if (!visited.IsKind(SyntaxKind.LogicalNotExpression)) return visited;
        if (!(visited.Operand is PrefixUnaryExpressionSyntax inner) ||
            !inner.IsKind(SyntaxKind.LogicalNotExpression))
            return visited;
        if (!IsLocalOrParameterBool(inner.Operand)) return visited;

        Bump(Verdict.SafeBoolFold, visited);
        Changed = true;
        return inner.Operand.WithTriviaFrom(visited);
    }

    private static bool TrySimplifyBool(BinaryExpressionSyntax node, out ExpressionSyntax result)
    {
        result = node;
        var kind = node.Kind();

        if (kind == SyntaxKind.EqualsExpression || kind == SyntaxKind.NotEqualsExpression)
        {
            bool literal;
            ExpressionSyntax other;
            if (TryBoolLiteral(node.Right, out literal)) other = node.Left;
            else if (TryBoolLiteral(node.Left, out literal)) other = node.Right;
            else return false;
            if (!IsDefinitelyBool(other)) return false;

            bool positive = (kind == SyntaxKind.EqualsExpression) == literal;
            result = positive ? other : Negate(other);
            return true;
        }

        if (kind == SyntaxKind.BitwiseAndExpression || kind == SyntaxKind.BitwiseOrExpression ||
            kind == SyntaxKind.ExclusiveOrExpression)
        {
            if (!SyntaxFactory.AreEquivalent(node.Left, node.Right, topLevel: false)) return false;
            if (!IsLocalOrParameterBool(node.Left)) return false;
            result = kind == SyntaxKind.ExclusiveOrExpression
                ? SyntaxFactory.LiteralExpression(SyntaxKind.FalseLiteralExpression)
                : node.Left;
            return true;
        }
        return false;
    }

    private static bool TryBoolLiteral(ExpressionSyntax e, out bool value)
    {
        var x = ConstEval.Unparen(e);
        if (x.IsKind(SyntaxKind.TrueLiteralExpression)) { value = true; return true; }
        if (x.IsKind(SyntaxKind.FalseLiteralExpression)) { value = false; return true; }
        value = false;
        return false;
    }

    private static ExpressionSyntax Negate(ExpressionSyntax e)
    {
        if (e.IsKind(SyntaxKind.LogicalNotExpression)) return ((PrefixUnaryExpressionSyntax)e).Operand;
        return SyntaxFactory.PrefixUnaryExpression(
            SyntaxKind.LogicalNotExpression,
            SyntaxFactory.ParenthesizedExpression(e.WithoutTrivia()));
    }

    private static bool IsDefinitelyBool(ExpressionSyntax e)
    {
        e = ConstEval.Unparen(e);
        switch (e)
        {
            case LiteralExpressionSyntax lit:
                return lit.IsKind(SyntaxKind.TrueLiteralExpression) ||
                       lit.IsKind(SyntaxKind.FalseLiteralExpression);
            case PrefixUnaryExpressionSyntax pu:
                return pu.IsKind(SyntaxKind.LogicalNotExpression);
            case BinaryExpressionSyntax be:
                switch (be.Kind())
                {
                    case SyntaxKind.EqualsExpression:
                    case SyntaxKind.NotEqualsExpression:
                    case SyntaxKind.LessThanExpression:
                    case SyntaxKind.LessThanOrEqualExpression:
                    case SyntaxKind.GreaterThanExpression:
                    case SyntaxKind.GreaterThanOrEqualExpression:
                    case SyntaxKind.LogicalAndExpression:
                    case SyntaxKind.LogicalOrExpression:
                        return true;
                }
                return false;
            case IdentifierNameSyntax id:
                return TryGetDeclaredValueType(id, out var type) && TypeIsBool(type);
            default:
                return false;
        }
    }

    private static bool TypeIsBool(TypeSyntax? type)
    {
        if (type is PredefinedTypeSyntax pt) return pt.Keyword.IsKind(SyntaxKind.BoolKeyword);
        if (type is IdentifierNameSyntax id) return id.Identifier.ValueText == "Boolean";
        if (type is QualifiedNameSyntax qn) return qn.Right.Identifier.ValueText == "Boolean";
        return false;
    }

    // Locals/parameters only: reading the same field twice can observe another thread.
    private static bool IsLocalOrParameterBool(ExpressionSyntax e)
    {
        e = ConstEval.Unparen(e);
        if (e.IsKind(SyntaxKind.TrueLiteralExpression) || e.IsKind(SyntaxKind.FalseLiteralExpression))
            return true;
        if (!(e is IdentifierNameSyntax id)) return false;
        return TryGetLocalOrParameterType(id, out var type) && TypeIsBool(type);
    }

    private static bool TryGetLocalOrParameterType(IdentifierNameSyntax id, out TypeSyntax? type)
    {
        string name = id.Identifier.ValueText;
        for (SyntaxNode? p = id.Parent; p != null; p = p.Parent)
        {
            if (p is BlockSyntax block)
            {
                foreach (var s in block.Statements)
                {
                    if (s is LocalDeclarationStatementSyntax ld)
                        foreach (var v in ld.Declaration.Variables)
                            if (v.Identifier.ValueText == name) { type = ld.Declaration.Type; return true; }
                    if (s is LocalFunctionStatementSyntax lf)
                        foreach (var prm in lf.ParameterList.Parameters)
                            if (prm.Identifier.ValueText == name) { type = prm.Type; return true; }
                }
            }
            else if (p is ForStatementSyntax fs && fs.Declaration != null)
            {
                foreach (var v in fs.Declaration.Variables)
                    if (v.Identifier.ValueText == name) { type = fs.Declaration.Type; return true; }
            }
            else if (p is ForEachStatementSyntax fe && fe.Identifier.ValueText == name)
            {
                type = fe.Type;
                return true;
            }
            else if (p is UsingStatementSyntax us && us.Declaration != null)
            {
                foreach (var v in us.Declaration.Variables)
                    if (v.Identifier.ValueText == name) { type = us.Declaration.Type; return true; }
            }
            else if (p is CatchDeclarationSyntax cd && cd.Identifier.ValueText == name)
            {
                type = cd.Type;
                return true;
            }
            else if (p is SimpleLambdaExpressionSyntax sl && sl.Parameter.Identifier.ValueText == name)
            {
                type = sl.Parameter.Type;
                return true;
            }
            else if (p is ParenthesizedLambdaExpressionSyntax pl)
            {
                foreach (var prm in pl.ParameterList.Parameters)
                    if (prm.Identifier.ValueText == name) { type = prm.Type; return true; }
            }
            else if (p is BaseMethodDeclarationSyntax method)
            {
                foreach (var prm in method.ParameterList.Parameters)
                    if (prm.Identifier.ValueText == name) { type = prm.Type; return true; }
                break;
            }
            else if (p is LocalFunctionStatementSyntax local)
            {
                foreach (var prm in local.ParameterList.Parameters)
                    if (prm.Identifier.ValueText == name) { type = prm.Type; return true; }
                break;
            }
            else if (p is TypeDeclarationSyntax)
            {
                break; // fields and properties are not locals
            }
        }
        type = null;
        return false;
    }

    // An identifier is pure only when it names a local or a parameter: a property getter
    // can have side effects, so it must not be dropped or duplicated. Fields and enum
    // members are conservatively treated like properties.
    private static bool IsPureIdentifier(IdentifierNameSyntax id)
        => TryGetLocalOrParameterType(id, out _);

    // Declared type of a local/parameter, used to reject user-defined operator overloads
    // when deciding whether an expression can be dropped or duplicated.
    private static TypeSyntax? ResolvePureIdentifierType(IdentifierNameSyntax id)
        => TryGetLocalOrParameterType(id, out var type) ? type : null;

    // ================================================================== else after exit
    private bool TryFlattenElse(IfStatementSyntax iff, List<StatementSyntax> output)
    {
        if (!_elseFlatten || iff.ContainsDirectives || iff.Else == null) return false;
        if (!IsTerminator(iff.Statement)) return false;

        var elseStmt = iff.Else.Statement;
        if (IsEmpty(elseStmt))
        {
            output.Add(iff.WithElse(null).WithTriviaFrom(iff));
            Bump(Verdict.SafeElseAfterExit, iff);
            return true;
        }

        output.Add(iff.WithElse(null).WithTriviaFrom(iff));
        EmitBranch(output, elseStmt, iff);
        Bump(Verdict.SafeElseAfterExit, iff);
        return true;
    }

    // ================================================================== trailing jumps
    private bool TryDropTrailingJump(BlockSyntax node, SyntaxList<StatementSyntax> list,
                                     out SyntaxList<StatementSyntax> result)
    {
        result = list;
        if (list.Count == 0 || node.ContainsDirectives) return false;

        var last = list[list.Count - 1];
        bool loopContinue = last is ContinueStatementSyntax && IsDirectLoopBody(node);
        bool voidReturn = last is ReturnStatementSyntax r && r.Expression == null && IsVoidBody(node);
        if (!loopContinue && !voidReturn) return false;

        Bump(loopContinue ? Verdict.SafeTrailingContinue : Verdict.SafeTrailingReturn, last);
        result = list.RemoveAt(list.Count - 1);
        return true;
    }

    private static bool IsDirectLoopBody(BlockSyntax node)
        => node.Parent is WhileStatementSyntax || node.Parent is DoStatementSyntax ||
           node.Parent is ForStatementSyntax || node.Parent is CommonForEachStatementSyntax;

    private static bool IsVoidBody(BlockSyntax node)
    {
        switch (node.Parent)
        {
            case MethodDeclarationSyntax m:
                return m.ReturnType is PredefinedTypeSyntax pt && pt.Keyword.IsKind(SyntaxKind.VoidKeyword);
            case ConstructorDeclarationSyntax _:
            case DestructorDeclarationSyntax _:
                return true;
            case AccessorDeclarationSyntax a:
                return !a.IsKind(SyntaxKind.GetAccessorDeclaration);
            case LocalFunctionStatementSyntax lf:
                return lf.ReturnType is PredefinedTypeSyntax lp && lp.Keyword.IsKind(SyntaxKind.VoidKeyword);
            case SimpleLambdaExpressionSyntax _:
            case ParenthesizedLambdaExpressionSyntax _:
                return true;
            default:
                return false;
        }
    }

    // ================================================================== while(true) single pass
    // while (true) { ...; break; }  or  while (true) { ...; return/throw; }
    // with no loop-carried jump can be replaced by its body.
    private static Decision? TrySinglePassLoop(WhileStatementSyntax loop, SyntaxList<StatementSyntax> stmts)
    {
        int last = stmts.Count - 1;
        while (last >= 0 && (stmts[last] is EmptyStatementSyntax || ConstEval.IsDeadIf(stmts[last])))
            last--;
        // DecideWhile only calls this for while(true). An empty body is therefore an infinite
        // loop, not a no-op: removing it would turn non-termination into a return.
        if (last < 0) return Decision.Of(Verdict.SkipInfinite);

        bool trailingBreak = stmts[last] is BreakStatementSyntax;
        bool terminal = stmts[last] is ReturnStatementSyntax || stmts[last] is ThrowStatementSyntax;
        if (!trailingBreak && !terminal) return null;

        var body = new List<StatementSyntax>();
        for (int i = 0; i < (trailingBreak ? last : last + 1); i++) body.Add(stmts[i]);

        var probe = SyntaxFactory.Block(body);
        var j = ScanJumps(probe);
        if (j.Break || j.Continue || j.Goto) return null;

        if (body.Count == 0) return Decision.Of(Verdict.SafeNoOp);

        var res = Decision.Of(Verdict.SafeWhileOnce);
        res.Replacement.AddRange(body);
        res.WrapInBlock = NeedsScope(body);
        return res;
    }

    // ================================================================== goto / label cleanup
    private bool CleanupLabelsAndGotos(List<StatementSyntax> list)
    {
        bool changed = false;

        // A label nobody jumps to is dead weight; its statement is not.
        for (int i = 0; i < list.Count; i++)
        {
            if (!(list[i] is LabeledStatementSyntax label)) continue;
            if (_gotoLabels.Contains(label.Identifier.ValueText)) continue;

            if (label.Statement is EmptyStatementSyntax)
            {
                list.RemoveAt(i);
                i--;
            }
            else
            {
                var inner = label.Statement.WithLeadingTrivia(
                    label.GetLeadingTrivia().AddRange(label.Statement.GetLeadingTrivia()));
                list[i] = inner;
            }
            Bump(Verdict.SafeGotoCleanup, label);
            changed = true;
        }

        // goto L; immediately followed by L: is a plain fall-through.
        for (int i = 0; i + 1 < list.Count; i++)
        {
            if (!(list[i] is GotoStatementSyntax g)) continue;
            if (!g.CaseOrDefaultKeyword.IsKind(SyntaxKind.None)) continue;
            if (!(g.Expression is IdentifierNameSyntax target)) continue;
            if (!(list[i + 1] is LabeledStatementSyntax next)) continue;
            if (next.Identifier.ValueText != target.Identifier.ValueText) continue;

            list[i + 1] = next.WithLeadingTrivia(g.GetLeadingTrivia().AddRange(next.GetLeadingTrivia()));
            Bump(Verdict.SafeGotoCleanup, g);
            list.RemoveAt(i);
            i--;
            changed = true;
        }
        return changed;
    }

    // ================================================================== bool return folding
    // if (c) return true; return false;   ->  return c;
    // if (c) return false; return true;   ->  return !(c);
    // if (c) return true; else return false; is handled too.
    private bool FoldBoolReturns(List<StatementSyntax> list)
    {
        bool changed = false;
        for (int i = 0; i < list.Count; i++)
        {
            if (!(list[i] is IfStatementSyntax iff) || iff.ContainsDirectives) continue;
            if (!TryBoolReturn(iff.Statement, out bool thenValue)) continue;

            if (iff.Else != null)
            {
                if (!TryBoolReturn(iff.Else.Statement, out bool elseValue)) continue;
                if (elseValue == thenValue) continue;
                list[i] = MakeBoolReturn(iff, iff.Condition, thenValue, iff);
                Bump(Verdict.SafeBoolFold, iff);
                changed = true;
                continue;
            }

            if (i + 1 >= list.Count) continue;
            if (!TryBoolReturn(list[i + 1], out bool nextValue)) continue;
            if (nextValue == thenValue) continue;

            var tail = list[i + 1];
            list[i] = MakeBoolReturn(iff, iff.Condition, thenValue, tail);
            list.RemoveAt(i + 1);
            Bump(Verdict.SafeBoolFold, iff);
            changed = true;
        }
        return changed;
    }

    private static ReturnStatementSyntax MakeBoolReturn(StatementSyntax first, ExpressionSyntax condition,
                                                        bool thenValue, StatementSyntax last)
    {
        ExpressionSyntax value;
        if (thenValue)
        {
            value = condition.WithoutTrivia();
        }
        else
        {
            value = SyntaxFactory.PrefixUnaryExpression(
                SyntaxKind.LogicalNotExpression,
                SyntaxFactory.ParenthesizedExpression(condition.WithoutTrivia()));
        }
        return SyntaxFactory.ReturnStatement(value)
            .WithLeadingTrivia(first.GetLeadingTrivia())
            .WithTrailingTrivia(last.GetTrailingTrivia());
    }

    private static bool TryBoolReturn(StatementSyntax s, out bool value)
    {
        value = false;
        if (s is BlockSyntax block)
        {
            if (block.Statements.Count != 1) return false;
            s = block.Statements[0];
        }
        if (!(s is ReturnStatementSyntax ret) || ret.Expression == null) return false;
        var e = ConstEval.Unparen(ret.Expression);
        if (e.IsKind(SyntaxKind.TrueLiteralExpression)) { value = true; return true; }
        if (e.IsKind(SyntaxKind.FalseLiteralExpression)) { value = false; return true; }
        return false;
    }

    // ================================================================== Unity debug-log stripping

    private static readonly HashSet<string> DebugLogMethods = new HashSet<string>(StringComparer.Ordinal)
    {
        "Log", "LogWarning", "LogError", "LogFormat", "LogException", "LogAssertion",
    };

    /// <summary>True for a statement like <c>Debug.Log(msg);</c> whose arguments
    /// are all pure (literals and proven locals/parameters): dropping the call
    /// cannot drop a side effect. Interpolated strings and calls are kept.</summary>
    private static bool TryStripDebugLog(ExpressionStatementSyntax es)
    {
        if (es.ContainsDirectives) return false;
        if (!(ConstEval.Unparen(es.Expression) is InvocationExpressionSyntax inv)) return false;
        if (!(inv.Expression is MemberAccessExpressionSyntax ma)) return false;
        if (!DebugLogMethods.Contains(ma.Name.Identifier.ValueText)) return false;
        string receiver = ma.Expression.ToString();
        bool isDebug = receiver == "Debug" ||
            (receiver.EndsWith(".Debug", StringComparison.Ordinal) &&
             !receiver.StartsWith("this.", StringComparison.Ordinal));
        if (!isDebug) return false;
        foreach (var arg in inv.ArgumentList.Arguments)
        {
            if (!ConstEval.IsPure(arg.Expression, IsPureIdentifier, ResolvePureIdentifierType)) return false;
        }
        return true;
    }

    // ================================================================== empty Unity callbacks

    private static readonly HashSet<string> UnityLifecycleCallbackNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "Awake", "Start", "Reset", "OnEnable", "OnDisable", "OnDestroy",
        "FixedUpdate", "Update", "LateUpdate", "OnGUI",
        "OnApplicationFocus", "OnApplicationPause", "OnApplicationQuit",
        "OnPreRender", "OnPostRender",
    };

    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        var visited = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
        if (!_removeEmptyUnityCallbacks) return visited;
        if (!IsRemovableEmptyUnityCallback(visited)) return visited;
        Bump(Verdict.SafeEmptyUnityCallback, visited);
        Changed = true;
        return null;
    }

    private static bool IsRemovableEmptyUnityCallback(MethodDeclarationSyntax m)
    {
        if (m.ContainsDirectives || m.AttributeLists.Count != 0) return false;
        if (!UnityLifecycleCallbackNames.Contains(m.Identifier.ValueText)) return false;
        if (m.Body == null || m.ExpressionBody != null || m.Body.Statements.Count != 0) return false;
        if (!(m.ReturnType is PredefinedTypeSyntax pt && pt.Keyword.IsKind(SyntaxKind.VoidKeyword))) return false;
        if (m.Modifiers.Any(k => k.IsKind(SyntaxKind.VirtualKeyword) || k.IsKind(SyntaxKind.AbstractKeyword) ||
                                 k.IsKind(SyntaxKind.OverrideKeyword) || k.IsKind(SyntaxKind.StaticKeyword) ||
                                 k.IsKind(SyntaxKind.PartialKeyword))) return false;
        if (!(m.Parent is TypeDeclarationSyntax type) || type.BaseList == null) return false;

        bool unityType = false;
        foreach (var bt in type.BaseList.Types)
        {
            string t = bt.Type.ToString();
            if (t == "MonoBehaviour" || t == "ScriptableObject" ||
                t.EndsWith(".MonoBehaviour", StringComparison.Ordinal) ||
                t.EndsWith(".ScriptableObject", StringComparison.Ordinal))
                unityType = true;
        }
        if (!unityType) return false;

        // Keep the method if anything in the file references it by name
        // (an explicit this.Update() call, nameof, etc.). The declaration
        // identifier is a token, not an IdentifierNameSyntax, so any match
        // here is a use.
        var root = m.Ancestors().OfType<CompilationUnitSyntax>().FirstOrDefault();
        if (root != null)
        {
            foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (id.Identifier.ValueText == m.Identifier.ValueText) return false;
            }
        }
        return true;
    }
}
