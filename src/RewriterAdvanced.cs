// Advanced transforms: state-machine simulation, constant locals, proxy inlining, expression folding.
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal sealed partial class CfgRewriter
{
    // ================================================================== expression folding
    public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax node)
    {
        var visited = (BinaryExpressionSyntax)base.VisitBinaryExpression(node)!;
        if (!_constFold) return visited;
        if (visited.ContainsDirectives) return visited;
        if (IsFoldableKind(visited.Kind()) && !InCheckedContext(visited))
        {
            if (ConstEval.TryFoldInt32(visited, out int v))
            {
                Bump(Verdict.SafeConstFold, visited);
                Changed = true;
                return ConstEval.IntLiteral(v).WithTriviaFrom(visited);
            }
            if (TrySimplifyIdentity(visited, out var simplified))
            {
                Bump(Verdict.SafeIdentityFold, visited);
                Changed = true;
                return simplified.WithTriviaFrom(visited);
            }
        }
        if (TrySimplifyBool(visited, out var boolSimplified))
        {
            Bump(Verdict.SafeBoolFold, visited);
            Changed = true;
            return boolSimplified.WithTriviaFrom(visited);
        }
        return visited;
    }

    // x + 0, x - 0, x | 0, x ^ 0, x << 0, x >> 0, x * 1, x / 1, x & -1 -> x.
    // Only applied when x is a local/parameter/field of an integer type, so float -0.0
    // and byte->int promotion cannot change behaviour.
    private static bool TrySimplifyIdentity(BinaryExpressionSyntax node, out ExpressionSyntax result)
    {
        result = node;
        var k = node.Kind();
        bool add = k == SyntaxKind.AddExpression;
        bool sub = k == SyntaxKind.SubtractExpression;
        bool mul = k == SyntaxKind.MultiplyExpression;
        bool div = k == SyntaxKind.DivideExpression;
        bool or = k == SyntaxKind.BitwiseOrExpression;
        bool xor = k == SyntaxKind.ExclusiveOrExpression;
        bool and = k == SyntaxKind.BitwiseAndExpression;
        bool shl = k == SyntaxKind.LeftShiftExpression;
        bool shr = k == SyntaxKind.RightShiftExpression;
        if (!(add || sub || mul || div || or || xor || and || shl || shr)) return false;

        if (TryIntLiteral(node.Right, out long rv) && IsIdentityInteger(node.Left))
        {
            if (rv == 0 && (add || sub || or || xor || shl || shr)) { result = node.Left; return true; }
            if (rv == 1 && (mul || div)) { result = node.Left; return true; }
            if (rv == -1 && and) { result = node.Left; return true; }
        }
        if (TryIntLiteral(node.Left, out long lv) && IsIdentityInteger(node.Right))
        {
            if (lv == 1 && mul) { result = node.Right; return true; }
            if (lv == 0 && (or || xor) && IsSignedIdentityInteger(node.Right)) { result = node.Right; return true; }
        }
        return false;
    }

    private static bool TryIntLiteral(ExpressionSyntax e, out long value)
    {
        value = 0;
        while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
        if (e is LiteralExpressionSyntax l)
        {
            switch (l.Kind())
            {
                case SyntaxKind.NumericLiteralExpression:
                    switch (l.Token.Value)
                    {
                        case int i: value = i; return true;
                        case uint ui: value = ui; return true;
                        case long ll: value = ll; return true;
                        case ulong ul: value = unchecked((long)ul); return true;
                    }
                    return false;
                case SyntaxKind.TrueLiteralExpression: value = 1; return true;
                case SyntaxKind.FalseLiteralExpression: value = 0; return true;
            }
        }
        if (e is PrefixUnaryExpressionSyntax pu && pu.IsKind(SyntaxKind.UnaryMinusExpression) &&
            TryIntLiteral(pu.Operand, out long inner))
        {
            value = -inner;
            return true;
        }
        return false;
    }

    private static bool IsIdentityInteger(ExpressionSyntax e)
    {
        while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
        if (!(e is IdentifierNameSyntax id)) return false;
        if (!TryGetDeclaredValueType(id, out var type) || type == null) return false;
        if (!(type is PredefinedTypeSyntax pt)) return false;
        var k = pt.Keyword.Kind();
        return k == SyntaxKind.IntKeyword || k == SyntaxKind.UIntKeyword ||
               k == SyntaxKind.LongKeyword || k == SyntaxKind.ULongKeyword;
    }

    private static bool IsSignedIdentityInteger(ExpressionSyntax e)
    {
        while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
        if (!(e is IdentifierNameSyntax id)) return false;
        if (!TryGetDeclaredValueType(id, out var type) || type == null) return false;
        if (!(type is PredefinedTypeSyntax pt)) return false;
        var k = pt.Keyword.Kind();
        return k == SyntaxKind.IntKeyword || k == SyntaxKind.LongKeyword;
    }

    // Resolve the declaration of a bare identifier (local, foreach variable, parameter,
    // lambda parameter, field, event field). Returns false when the name is not found.
    private static bool TryGetDeclaredValueType(IdentifierNameSyntax id, out TypeSyntax? type)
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
            else if (p is MethodDeclarationSyntax m)
            {
                foreach (var prm in m.ParameterList.Parameters)
                    if (prm.Identifier.ValueText == name) { type = prm.Type; return true; }
                break;
            }
            else if (p is TypeDeclarationSyntax td)
            {
                foreach (var member in td.Members)
                {
                    if (member is FieldDeclarationSyntax fd)
                        foreach (var v in fd.Declaration.Variables)
                            if (v.Identifier.ValueText == name) { type = fd.Declaration.Type; return true; }
                    if (member is EventFieldDeclarationSyntax efd)
                        foreach (var v in efd.Declaration.Variables)
                            if (v.Identifier.ValueText == name) { type = efd.Declaration.Type; return true; }
                }
                break;
            }
        }
        type = null;
        return false;
    }

    private static bool TryGetSelfAssignment(ExpressionSyntax expr, out IdentifierNameSyntax? target)
    {
        target = null;
        while (expr is ParenthesizedExpressionSyntax p) expr = p.Expression;
        if (!(expr is AssignmentExpressionSyntax a) || !a.IsKind(SyntaxKind.SimpleAssignmentExpression))
            return false;
        if (!(a.Left is IdentifierNameSyntax left) || !(a.Right is IdentifierNameSyntax right))
            return false;
        if (left.Identifier.ValueText != right.Identifier.ValueText) return false;
        if (!TryGetDeclaredValueType(left, out var type) || type == null) return false;
        target = left;
        return true;
    }

    private static bool IsFoldableKind(SyntaxKind k)
    {
        switch (k)
        {
            case SyntaxKind.AddExpression:
            case SyntaxKind.SubtractExpression:
            case SyntaxKind.MultiplyExpression:
            case SyntaxKind.DivideExpression:
            case SyntaxKind.ModuloExpression:
            case SyntaxKind.LeftShiftExpression:
            case SyntaxKind.RightShiftExpression:
            case SyntaxKind.BitwiseAndExpression:
            case SyntaxKind.BitwiseOrExpression:
            case SyntaxKind.ExclusiveOrExpression:
                return true;
        }
        return false;
    }

    private static bool InCheckedContext(SyntaxNode n)
    {
        for (var p = n.Parent; p != null; p = p.Parent)
            if (p is CheckedExpressionSyntax) return true;
        return false;
    }

    public override SyntaxNode? VisitConditionalExpression(ConditionalExpressionSyntax node)
    {
        var visited = (ConditionalExpressionSyntax)base.VisitConditionalExpression(node)!;
        if (!_constFold) return visited;
        if (visited.ContainsDirectives) return visited;
        if (!ConstEval.TryBool(visited.Condition, out bool c)) return visited;

        var chosen = c ? visited.WhenTrue : visited.WhenFalse;
        Bump(Verdict.SafeConstTernary, visited);
        Changed = true;
        return chosen.WithTriviaFrom(visited);
    }

    // ================================================================== proxy inlining
    private sealed class ProxyInfo
    {
        public string Name = "";
        public int Arity;
        public string ReturnType = "";
        public string[] ParamTypes = Array.Empty<string>();
        public InvocationExpressionSyntax? Template;
        public ExpressionSyntax? Body;
        public string[] ParamNames = Array.Empty<string>();
        public bool EmptyVoid;
        public TypeDeclarationSyntax? ContainingType;
    }

    private static string Key(string name, int arity) => name + "#" + arity;
    private static string TypeText(TypeSyntax t) => t.WithoutTrivia().ToString();
    private static string RetText(MethodDeclarationSyntax m) => TypeText(m.ReturnType);

    private static bool IsStatic(MethodDeclarationSyntax m) => m.Modifiers.Any(SyntaxKind.StaticKeyword);

    private static bool IsVoid(MethodDeclarationSyntax m)
        => m.ReturnType is PredefinedTypeSyntax pt && pt.Keyword.IsKind(SyntaxKind.VoidKeyword);

    private static bool TryGetReturnExpr(MethodDeclarationSyntax m, out ExpressionSyntax? expr)
    {
        expr = null;
        if (m.ExpressionBody != null) { expr = m.ExpressionBody.Expression; return true; }
        if (m.Body != null && m.Body.Statements.Count == 1 && m.Body.Statements[0] is ReturnStatementSyntax r &&
            r.Expression != null)
        { expr = r.Expression; return true; }
        return false;
    }

    private static bool SimpleParameters(MethodDeclarationSyntax m, out ParameterSyntax[] ps)
    {
        ps = Array.Empty<ParameterSyntax>();
        if (m.ParameterList == null) return false;
        var list = m.ParameterList.Parameters;
        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            if (p.Type == null || p.Identifier.IsKind(SyntaxKind.None)) return false;
            if (!p.Modifiers.Any(SyntaxKind.None) && p.Modifiers.Count > 0) return false;
        }
        ps = list.ToArray();
        return true;
    }

    private void CollectProxies(SyntaxNode root)
    {
        var methods = root.DescendantNodes().OfType<MethodDeclarationSyntax>().ToList();
        var byKey = new Dictionary<string, List<MethodDeclarationSyntax>>(StringComparer.Ordinal);
        var nameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var m in methods)
        {
            var k = Key(m.Identifier.ValueText, m.ParameterList?.Parameters.Count ?? 0);
            if (!byKey.TryGetValue(k, out var l)) byKey[k] = l = new List<MethodDeclarationSyntax>();
            l.Add(m);
            nameCounts.TryGetValue(m.Identifier.ValueText, out int c);
            nameCounts[m.Identifier.ValueText] = c + 1;
        }

        foreach (var m in methods)
        {
            // the proxy name must be unique in the whole tree (any arity) to avoid overload confusion
            if (!nameCounts.TryGetValue(m.Identifier.ValueText, out int nc) || nc != 1) continue;
            if (m.TypeParameterList != null || m.AttributeLists.Count != 0) continue;
            if (!IsStatic(m)) continue;
            if (m.Modifiers.Any(SyntaxKind.VirtualKeyword) || m.Modifiers.Any(SyntaxKind.OverrideKeyword) ||
                m.Modifiers.Any(SyntaxKind.AbstractKeyword) || m.Modifiers.Any(SyntaxKind.AsyncKeyword) ||
                m.Modifiers.Any(SyntaxKind.UnsafeKeyword) || m.Modifiers.Any(SyntaxKind.ExternKeyword)) continue;
            if (!SimpleParameters(m, out var ps)) continue;

            var containingType = m.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();

            if (IsVoid(m) && m.Body != null && m.Body.Statements.Count == 0)
            {
                var empty = new ProxyInfo
                {
                    Name = m.Identifier.ValueText,
                    Arity = ps.Length,
                    ReturnType = "void",
                    ParamTypes = ps.Select(p => TypeText(p.Type!)).ToArray(),
                    EmptyVoid = true,
                    ContainingType = containingType,
                };
                _proxies[Key(empty.Name, empty.Arity)] = empty;
                continue;
            }

            if (!TryGetReturnExpr(m, out var expr) || expr == null) continue;

            if (expr is InvocationExpressionSyntax call && call.Expression is IdentifierNameSyntax targetId)
            {
                if (call.ArgumentList.Arguments.Count != ps.Length) continue;

                bool argsAreParams = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    var a = call.ArgumentList.Arguments[i];
                    if (a.NameColon != null || !a.RefKindKeyword.IsKind(SyntaxKind.None) ||
                        !(a.Expression is IdentifierNameSyntax aid) ||
                        aid.Identifier.ValueText != ps[i].Identifier.ValueText)
                    { argsAreParams = false; break; }
                }
                if (!argsAreParams) continue;

                string targetKey = Key(targetId.Identifier.ValueText, ps.Length);
                if (!byKey.TryGetValue(targetKey, out var candidates) || candidates.Count != 1) continue;
                var target = candidates[0];
                if (ReferenceEquals(target, m)) continue;
                if (!IsStatic(target) || target.TypeParameterList != null) continue;
                if (RetText(target) != RetText(m)) continue;
                if (!SimpleParameters(target, out var tps) || tps.Length != ps.Length) continue;

                bool typesMatch = true;
                for (int i = 0; i < ps.Length; i++)
                    if (TypeText(ps[i].Type!) != TypeText(tps[i].Type!)) { typesMatch = false; break; }
                if (!typesMatch) continue;

                var info = new ProxyInfo
                {
                    Name = m.Identifier.ValueText,
                    Arity = ps.Length,
                    ReturnType = RetText(m),
                    ParamTypes = ps.Select(p => TypeText(p.Type!)).ToArray(),
                    Template = call,
                    ContainingType = containingType,
                };
                _proxies[Key(info.Name, info.Arity)] = info;
                continue;
            }

            // Identity / tiny body, e.g. `static bool B(bool b) { return b; }` or `return x + 1;`.
            if (IsSimpleParameterExpression(expr, ps))
            {
                var info = new ProxyInfo
                {
                    Name = m.Identifier.ValueText,
                    Arity = ps.Length,
                    ReturnType = RetText(m),
                    ParamTypes = ps.Select(p => TypeText(p.Type!)).ToArray(),
                    Body = expr,
                    ParamNames = ps.Select(p => p.Identifier.ValueText).ToArray(),
                    ContainingType = containingType,
                };
                _proxies[Key(info.Name, info.Arity)] = info;
            }
        }

        // A proxy that forwards to an empty void method is itself effectively empty.
        bool grew;
        do
        {
            grew = false;
            foreach (var p in _proxies.Values)
            {
                if (p.EmptyVoid || p.Template == null) continue;
                if (!(p.Template.Expression is IdentifierNameSyntax targetId)) continue;
                if (!_proxies.TryGetValue(Key(targetId.Identifier.ValueText, p.Arity), out var target)) continue;
                if (!target.EmptyVoid) continue;
                p.EmptyVoid = true;
                grew = true;
            }
        } while (grew);
    }

    // An expression built only from the method's parameters, literals and side-effect-free
    // operators. Such a body can be substituted at a call site when all arguments are pure.
    private static bool IsSimpleParameterExpression(ExpressionSyntax e, ParameterSyntax[] ps)
    {
        switch (e)
        {
            case IdentifierNameSyntax id:
                return ps.Any(p => p.Identifier.ValueText == id.Identifier.ValueText);
            case LiteralExpressionSyntax _:
                return true;
            case ParenthesizedExpressionSyntax p:
                return IsSimpleParameterExpression(p.Expression, ps);
            case PrefixUnaryExpressionSyntax pu when
                pu.IsKind(SyntaxKind.UnaryPlusExpression) ||
                pu.IsKind(SyntaxKind.BitwiseNotExpression) || pu.IsKind(SyntaxKind.LogicalNotExpression):
                return IsSimpleParameterExpression(pu.Operand, ps);
            case BinaryExpressionSyntax b when IsSimpleBinaryKind(b.Kind()):
                return IsSimpleParameterExpression(b.Left, ps) && IsSimpleParameterExpression(b.Right, ps);
            case ConditionalExpressionSyntax c:
                return IsSimpleParameterExpression(c.Condition, ps) &&
                       IsSimpleParameterExpression(c.WhenTrue, ps) &&
                       IsSimpleParameterExpression(c.WhenFalse, ps);
        }
        return false;
    }

    // Deliberately excludes + - * / % and numeric casts: inlining them into a `checked { }` call
    // site would change overflow behaviour compared to the original method body.
    private static bool IsSimpleBinaryKind(SyntaxKind k)
    {
        switch (k)
        {
            case SyntaxKind.LeftShiftExpression:
            case SyntaxKind.RightShiftExpression:
            case SyntaxKind.BitwiseAndExpression:
            case SyntaxKind.BitwiseOrExpression:
            case SyntaxKind.ExclusiveOrExpression:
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
    }

    public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
        if (!_proxy) return visited;
        if (!(visited.Expression is IdentifierNameSyntax id)) return visited;
        if (!_proxies.TryGetValue(Key(id.Identifier.ValueText, visited.ArgumentList.Arguments.Count), out var p))
            return visited;
        if (p.Template == null && p.Body == null) return visited;

        foreach (var a in visited.ArgumentList.Arguments)
            if (a.NameColon != null || !a.RefKindKeyword.IsKind(SyntaxKind.None)) return visited;

        var callType = node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        if (callType == null || !ReferenceEquals(callType, p.ContainingType)) return visited;

        if (IsShadowedAt(visited, id.Identifier.ValueText)) return visited;
        if (InsideProxyDefinition(visited)) return visited;

        if (p.Template != null)
        {
            var inlined = p.Template.WithArgumentList(visited.ArgumentList).WithTriviaFrom(visited);
            Bump(Verdict.SafeProxyInline, visited);
            Changed = true;
            return inlined;
        }

        // Body-based inlining: every argument must be pure, otherwise repeating it (or reordering
        // it) inside the expression could change evaluation semantics.
        foreach (var a in visited.ArgumentList.Arguments)
            if (!ConstEval.IsPure(a.Expression)) return visited;

        var map = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);
        for (int i = 0; i < p.ParamNames.Length && i < visited.ArgumentList.Arguments.Count; i++)
            map[p.ParamNames[i]] = visited.ArgumentList.Arguments[i].Expression;

        var expr = (ExpressionSyntax)new ParameterSubstituter(map).Visit(p.Body!)!;
        Bump(Verdict.SafeProxyInline, visited);
        Changed = true;
        return expr.WithTriviaFrom(visited);
    }

    private sealed class ParameterSubstituter : CSharpSyntaxRewriter
    {
        private readonly Dictionary<string, ExpressionSyntax> _map;
        public ParameterSubstituter(Dictionary<string, ExpressionSyntax> map)
            : base(visitIntoStructuredTrivia: false) { _map = map; }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            if (!_map.TryGetValue(node.Identifier.ValueText, out var rep)) return node;
            if (IsNamePosition(node)) return node;
            return rep.WithTriviaFrom(node);
        }
    }

    // A call to a static, unique, void method whose body is (transitively) empty does nothing.
    private bool TryDropEmptyProxyCall(ExpressionStatementSyntax es)
    {
        if (!_proxy) return false;
        if (!(es.Expression is InvocationExpressionSyntax inv)) return false;
        if (!(inv.Expression is IdentifierNameSyntax id)) return false;
        if (!_proxies.TryGetValue(Key(id.Identifier.ValueText, inv.ArgumentList.Arguments.Count), out var p))
            return false;
        if (!p.EmptyVoid) return false;

        foreach (var a in inv.ArgumentList.Arguments)
            if (a.NameColon != null || !a.RefKindKeyword.IsKind(SyntaxKind.None) ||
                !ConstEval.IsPure(a.Expression)) return false;

        var callType = es.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        if (callType == null || !ReferenceEquals(callType, p.ContainingType)) return false;
        if (IsShadowedAt(es, id.Identifier.ValueText)) return false;
        return true;
    }

    private static bool IsShadowedAt(SyntaxNode node, string name)
    {
        for (var p = node.Parent; p != null; p = p.Parent)
        {
            switch (p)
            {
                case ParameterSyntax ps when ps.Identifier.ValueText == name: return true;
                case VariableDeclaratorSyntax vd when vd.Identifier.ValueText == name: return true;
                case SingleVariableDesignationSyntax sd when sd.Identifier.ValueText == name: return true;
                case LocalFunctionStatementSyntax lf when lf.Identifier.ValueText == name: return true;
                case ForEachStatementSyntax fe when fe.Identifier.ValueText == name: return true;
                case CatchDeclarationSyntax cd when cd.Identifier.ValueText == name: return true;
            }
        }
        return false;
    }

    private bool InsideProxyDefinition(SyntaxNode node)
    {
        for (var p = node.Parent; p != null; p = p.Parent)
            if (p is MethodDeclarationSyntax m &&
                _proxies.ContainsKey(Key(m.Identifier.ValueText, m.ParameterList?.Parameters.Count ?? 0)))
                return true;
        return false;
    }

    // ================================================================== constant fields
    // Replace `private const int/bool Name = <literal>;` uses inside the declaring type with the
    // literal value. The declarations are kept, so the declaration/directive invariants hold.
    public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
        => RewriteConstFields((ClassDeclarationSyntax)base.VisitClassDeclaration(node)!);

    public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax node)
        => RewriteConstFields((StructDeclarationSyntax)base.VisitStructDeclaration(node)!);

    private T RewriteConstFields<T>(T node) where T : TypeDeclarationSyntax
    {
        if (!_constFold) return node;
        if (node.ContainsDirectives) return node;

        var map = CollectConstFields(node);
        if (map.Count == 0) return node;

        var sub = new ConstFieldSubstituter(map);
        var result = (T)sub.Visit(node)!;

        // Safety net: if any value use of a substituted name survives, cancel the whole pass.
        foreach (var idn in result.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (!map.ContainsKey(idn.Identifier.ValueText)) continue;
            if (IsNamePosition(idn)) continue;
            if (IsWriteTarget(idn)) continue;
            if (idn.Parent is GotoStatementSyntax) continue;
            if (InNameOf(idn)) continue;
            return node;
        }

        if (sub.Replacements == 0) return node;
        for (int i = 0; i < sub.Replacements; i++) Bump(Verdict.SafeConstField, result);
        Changed = true;
        return result;
    }

    private static bool InNameOf(SyntaxNode node)
    {
        for (var a = node.Parent; a != null; a = a.Parent)
            if (a is InvocationExpressionSyntax inv && inv.Expression is IdentifierNameSyntax nm &&
                nm.Identifier.ValueText == "nameof")
                return true;
        return false;
    }

    private static Dictionary<string, ExpressionSyntax> CollectConstFields(TypeDeclarationSyntax type)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        void Count(string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            counts.TryGetValue(name, out int c);
            counts[name] = c + 1;
        }

        foreach (var n in type.DescendantNodesAndSelf())
        {
            switch (n)
            {
                case VariableDeclaratorSyntax vd: Count(vd.Identifier.ValueText); break;
                case ParameterSyntax p: Count(p.Identifier.ValueText); break;
                case TypeParameterSyntax tp: Count(tp.Identifier.ValueText); break;
                case MethodDeclarationSyntax m: Count(m.Identifier.ValueText); break;
                case LocalFunctionStatementSyntax lf: Count(lf.Identifier.ValueText); break;
                case PropertyDeclarationSyntax pd: Count(pd.Identifier.ValueText); break;
                case EventDeclarationSyntax ed: Count(ed.Identifier.ValueText); break;
                case SingleVariableDesignationSyntax sv: Count(sv.Identifier.ValueText); break;
                case ForEachStatementSyntax fe: Count(fe.Identifier.ValueText); break;
                case CatchDeclarationSyntax cd: Count(cd.Identifier.ValueText); break;
                case EnumMemberDeclarationSyntax em: Count(em.Identifier.ValueText); break;
                case TypeDeclarationSyntax td: Count(td.Identifier.ValueText); break;
                case DelegateDeclarationSyntax dd: Count(dd.Identifier.ValueText); break;
            }
        }

        var map = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);
        foreach (var member in type.Members.OfType<FieldDeclarationSyntax>())
        {
            if (!member.Modifiers.Any(SyntaxKind.ConstKeyword)) continue;
            if (member.Declaration.Variables.Count != 1) continue;
            var v = member.Declaration.Variables[0];
            if (v.Initializer == null) continue;
            string name = v.Identifier.ValueText;
            if (counts.TryGetValue(name, out int c) && c != 1) continue;
            if (!(member.Declaration.Type is PredefinedTypeSyntax pt)) continue;

            if (pt.Keyword.IsKind(SyntaxKind.IntKeyword))
            {
                if (!ConstEval.TryInt(v.Initializer.Value, out long lv)) continue;
                if (lv < int.MinValue || lv > int.MaxValue) continue;
                map[name] = SyntaxFactory.ParenthesizedExpression(ConstEval.IntLiteral((int)lv));
            }
            else if (pt.Keyword.IsKind(SyntaxKind.BoolKeyword))
            {
                if (!ConstEval.TryBool(v.Initializer.Value, out bool bv)) continue;
                map[name] = SyntaxFactory.ParenthesizedExpression(
                    SyntaxFactory.LiteralExpression(bv ? SyntaxKind.TrueLiteralExpression : SyntaxKind.FalseLiteralExpression));
            }
        }
        return map;
    }

    private sealed class ConstFieldSubstituter : CSharpSyntaxRewriter
    {
        private readonly Dictionary<string, ExpressionSyntax> _map;
        public int Replacements { get; private set; }
        public ConstFieldSubstituter(Dictionary<string, ExpressionSyntax> map)
            : base(visitIntoStructuredTrivia: false) { _map = map; }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            if (!_map.TryGetValue(node.Identifier.ValueText, out var rep)) return node;
            if (IsNamePosition(node)) return node;
            if (IsWriteTarget(node)) return node;
            if (node.Parent is GotoStatementSyntax) return node;
            if (node.Parent is QualifiedNameSyntax || node.Parent is AliasQualifiedNameSyntax) return node;
            if (InNameOf(node)) return node;
            Replacements++;
            return rep.WithTriviaFrom(node);
        }
    }

    // ================================================================== constant locals
    private sealed class ConstLocalSubstituter : CSharpSyntaxRewriter
    {
        private readonly Dictionary<string, ExpressionSyntax> _map;
        public ConstLocalSubstituter(Dictionary<string, ExpressionSyntax> map)
            : base(visitIntoStructuredTrivia: false) { _map = map; }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            if (!_map.TryGetValue(node.Identifier.ValueText, out var rep)) return node;
            if (IsNamePosition(node)) return node;   // obj.field, List<T>, named arg, ...
            if (IsWriteTarget(node)) return node;    // s = ..., s++, ref s
            return rep.WithTriviaFrom(node);
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            // never rewrite inside nameof(...)
            if (node.Expression is IdentifierNameSyntax id && id.Identifier.ValueText == "nameof") return node;
            return base.VisitInvocationExpression(node);
        }
    }

    // True when the identifier is a member name, a type name or another syntactic name that
    // does NOT denote a local variable. Rewriting such a position would corrupt the code.
    private static bool IsNamePosition(IdentifierNameSyntax node)
    {
        var p = node.Parent;
        switch (p)
        {
            case null: return true;
            case MemberAccessExpressionSyntax ma when ma.Name == node: return true;
            case MemberBindingExpressionSyntax _: return true;
            case QualifiedNameSyntax qn when qn.Right == node: return true;
            case AliasQualifiedNameSyntax _: return true;
            case NameColonSyntax _: return true;
            case NameEqualsSyntax _: return true;
            case TypeArgumentListSyntax _: return true;
            case AttributeSyntax _: return true;
            case CastExpressionSyntax ce when ce.Type == node: return true;
            case TypeOfExpressionSyntax te when te.Type == node: return true;
            case SizeOfExpressionSyntax se when se.Type == node: return true;
            case DefaultExpressionSyntax de when de.Type == node: return true;
            case ObjectCreationExpressionSyntax oc when oc.Type == node: return true;
            case StackAllocArrayCreationExpressionSyntax sa when sa.Type == node: return true;
            case VariableDeclarationSyntax vd when vd.Type == node: return true;
            case ParameterSyntax ps when ps.Type == node: return true;
            case MethodDeclarationSyntax md when md.ReturnType == node: return true;
            case PropertyDeclarationSyntax pd when pd.Type == node: return true;
            case FieldDeclarationSyntax fd when fd.Declaration.Type == node: return true;
            case EventFieldDeclarationSyntax efd when efd.Declaration.Type == node: return true;
            case EventDeclarationSyntax ed when ed.Type == node: return true;
            case BaseTypeSyntax bt when bt.Type == node: return true;
            case TypeConstraintSyntax tc when tc.Type == node: return true;
            case UsingDirectiveSyntax ud when ud.Name == node: return true;
            case BinaryExpressionSyntax be when
                (be.IsKind(SyntaxKind.IsExpression) || be.IsKind(SyntaxKind.AsExpression)) &&
                be.Right == node: return true;
        }
        if (p is NullableTypeSyntax || p is ArrayTypeSyntax || p is PointerTypeSyntax) return true;
        return false;
    }

    private static bool IsWriteTarget(IdentifierNameSyntax idn)
    {
        if (idn.Parent is AssignmentExpressionSyntax asg && asg.Left == idn) return true;
        if (idn.Parent is PrefixUnaryExpressionSyntax pu &&
            (pu.IsKind(SyntaxKind.PreIncrementExpression) || pu.IsKind(SyntaxKind.PreDecrementExpression) ||
             pu.IsKind(SyntaxKind.AddressOfExpression)) && pu.Operand == idn) return true;
        if (idn.Parent is PostfixUnaryExpressionSyntax post &&
            (post.IsKind(SyntaxKind.PostIncrementExpression) || post.IsKind(SyntaxKind.PostDecrementExpression)) &&
            post.Operand == idn) return true;
        if (idn.Parent is ArgumentSyntax arg && !arg.RefKindKeyword.IsKind(SyntaxKind.None)) return true;
        if (idn.Parent is RefExpressionSyntax) return true;
        return false;
    }

    private sealed class ConstFolder : CSharpSyntaxRewriter
    {
        public ConstFolder() : base(visitIntoStructuredTrivia: false) { }

        public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax node)
        {
            var v = (BinaryExpressionSyntax)base.VisitBinaryExpression(node)!;
            if (v.ContainsDirectives || InCheckedContext(v) || !IsFoldableKind(v.Kind())) return v;
            if (ConstEval.TryFoldInt32(v, out int r)) return ConstEval.IntLiteral(r).WithTriviaFrom(v);
            if (TrySimplifyIdentity(v, out var simplified)) return simplified.WithTriviaFrom(v);
            return v;
        }
    }

    private bool TrySubstituteConstLocals(BlockSyntax block, out BlockSyntax replaced)
    {
        replaced = block;
        var map = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);
        var decls = new HashSet<SyntaxNode>();

        int considered = 0;
        foreach (var s in block.Statements)
        {
            if (considered >= 64) break;
            if (!(s is LocalDeclarationStatementSyntax ld)) continue;
            if (!ld.UsingKeyword.IsKind(SyntaxKind.None)) continue;
            if (ld.Declaration.Variables.Count != 1) continue;
            var v = ld.Declaration.Variables[0];
            if (v.Initializer == null) continue;
            considered++;
            var cv = ConstEval.Eval(v.Initializer.Value);
            if (!cv.IsKnown) continue;
            if (!TryConstLocalType(ld.Declaration.Type, cv, out bool isBool)) continue;

            string name = v.Identifier.ValueText;
            if (map.ContainsKey(name)) continue;
            if (!IsNameSafe(block, name, ld)) continue;

            ExpressionSyntax rep = isBool
                ? SyntaxFactory.LiteralExpression(cv.Bool ? SyntaxKind.TrueLiteralExpression : SyntaxKind.FalseLiteralExpression)
                : ConstEval.IntLiteral((int)cv.Int);
            map[name] = SyntaxFactory.ParenthesizedExpression(rep);
            decls.Add(s);
        }

        if (map.Count == 0) return false;

        var sub = new ConstLocalSubstituter(map);
        var folder = new ConstFolder();
        var stmts = new List<StatementSyntax>(block.Statements.Count);
        foreach (var s in block.Statements)
        {
            if (decls.Contains(s)) continue;
            var subbed = (StatementSyntax)sub.Visit(s)!;
            stmts.Add((StatementSyntax)folder.Visit(subbed)!);
        }

        // Safety net: no value use of a removed local may survive substitution.
        foreach (var s in stmts)
            foreach (var idn in s.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            {
                if (!map.ContainsKey(idn.Identifier.ValueText)) continue;
                if (IsNamePosition(idn)) continue;
                return false;
            }

        replaced = block.WithStatements(SyntaxFactory.List(stmts));
        foreach (var _ in map) Bump(Verdict.SafeConstLocal, block);
        Changed = true;
        return true;
    }

    private static bool TryConstLocalType(TypeSyntax type, in ConstValue cv, out bool isBool)
    {
        isBool = false;
        if (type is PredefinedTypeSyntax pt)
        {
            if (pt.Keyword.IsKind(SyntaxKind.IntKeyword)) return cv.IsInt && cv.Int32 && cv.Int >= int.MinValue && cv.Int <= int.MaxValue;
            if (pt.Keyword.IsKind(SyntaxKind.BoolKeyword)) { isBool = cv.IsBool; return cv.IsBool; }
            return false;
        }
        if (type is IdentifierNameSyntax id && id.Identifier.ValueText == "var")
        {
            if (cv.IsBool) { isBool = true; return true; }
            return cv.IsInt && cv.Int32 && cv.Int >= int.MinValue && cv.Int <= int.MaxValue;
        }
        return false;
    }

    private static bool IsNameSafe(BlockSyntax block, string name, SyntaxNode ownDecl)
    {
        bool InOwn(SyntaxNode n) => n.SpanStart >= ownDecl.SpanStart && n.Span.End <= ownDecl.Span.End;

        foreach (var n in block.DescendantNodes())
        {
            if (InOwn(n)) continue;
            switch (n)
            {
                case VariableDeclaratorSyntax vd when vd.Identifier.ValueText == name:
                    return false;
                case ParameterSyntax ps when ps.Identifier.ValueText == name:
                    return false;
                case SingleVariableDesignationSyntax sd when sd.Identifier.ValueText == name:
                    return false;
                case ForEachStatementSyntax fe when fe.Identifier.ValueText == name:
                    return false;
                case CatchDeclarationSyntax cd when cd.Identifier.ValueText == name:
                    return false;
                case LocalFunctionStatementSyntax lf when lf.Identifier.ValueText == name:
                    return false;
            }
        }

        foreach (var idn in block.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (idn.Identifier.ValueText != name || InOwn(idn)) continue;

            if (IsNamePosition(idn)) continue;
            if (idn.Ancestors().Any(a => a is PatternSyntax)) return false;
            if (IsWriteTarget(idn)) return false;

            for (var a = idn.Parent; a != null; a = a.Parent)
            {
                if (a is InvocationExpressionSyntax inv && inv.Expression is IdentifierNameSyntax nm &&
                    nm.Identifier.ValueText == "nameof") return false;
                if (a is AnonymousFunctionExpressionSyntax || a is LocalFunctionStatementSyntax) return false;
            }
        }
        return true;
    }

    // ================================================================== state machine
    private sealed class StateSection
    {
        public readonly List<StatementSyntax> Body = new List<StatementSyntax>();
        public long Next;
        public long Next2;
        public bool Terminal;
        public bool Conditional;
        public ExpressionSyntax? Condition;
    }

    private Decision DecideStateMachine(WhileStatementSyntax loop, SwitchStatementSyntax sw, string stateName,
                                        int idx, SyntaxList<StatementSyntax> stmts, StatementSyntax? prev,
                                        SyntaxList<StatementSyntax> parentList, int parentIndex)
    {
        // the state variable must not be used anywhere after the loop in the same block
        for (int k = parentIndex + 1; k < parentList.Count; k++)
            if (ContainsStateReference(parentList[k], stateName))
                return Decision.Of(Verdict.SkipStateMachineUse);
        // Find "int state = <const>;" earlier in the same block. Real decompiled code usually
        // declares several locals between the state variable and the loop, so looking only at
        // the immediately preceding statement is too strict.
        LocalDeclarationStatementSyntax? stateDecl = null;
        for (int k = parentIndex - 1; k >= 0; k--)
        {
            var s = parentList[k];
            if (s is LocalDeclarationStatementSyntax l &&
                l.Declaration.Variables.Count == 1 &&
                l.Declaration.Variables[0].Identifier.ValueText == stateName)
            {
                stateDecl = l;
                break;
            }
            // any read/write of the state between the declaration and the loop -> ambiguous entry
            if (ContainsStateReference(s, stateName)) return Decision.Of(Verdict.SkipStateMachineEntry);
        }
        if (stateDecl == null) return Decision.Of(Verdict.SkipStateMachineEntry);
        if (!stateDecl.UsingKeyword.IsKind(SyntaxKind.None)) return Decision.Of(Verdict.SkipStateMachineEntry);
        var decl = stateDecl.Declaration.Variables[0];
        if (decl.Initializer == null) return Decision.Of(Verdict.SkipStateMachineEntry);
        if (!ConstEval.TryInt(decl.Initializer.Value, out long start))
            return Decision.Of(Verdict.SkipStateMachineEntry);

        // statements after the switch may only be empty / dead-if / break (fallback)
        for (int i = idx + 1; i < stmts.Count; i++)
        {
            var s = stmts[i];
            if (s is EmptyStatementSyntax || ConstEval.IsDeadIf(s)) continue;
            if (s is BreakStatementSyntax) continue;
            return Decision.Of(Verdict.SkipStateMachineComplex);
        }

        var byState = new Dictionary<long, SwitchSectionSyntax>();
        foreach (var sec in sw.Sections)
            foreach (var label in sec.Labels)
            {
                if (label is CaseSwitchLabelSyntax cl)
                {
                    if (!ConstEval.TryInt(cl.Value, out long v)) return Decision.Of(Verdict.SkipUnknownLabel);
                    if (byState.ContainsKey(v)) return Decision.Of(Verdict.SkipStateMachineComplex);
                    byState[v] = sec;
                }
                else if (!(label is DefaultSwitchLabelSyntax))
                    return Decision.Of(Verdict.SkipUnknownLabel);
            }

        bool conditional = sw.Sections.Any(s => ContainsConditionalTransition(s, stateName));
        if (conditional && HasCrossSectionLocalUse(sw))
            return Decision.Of(Verdict.SkipStateMachineComplex);

        var cache = new Dictionary<SwitchSectionSyntax, StateSection>();
        var path = new HashSet<long>();
        var body = new List<StatementSyntax>();
        int budget = 0;
        bool usedConditional = false;
        var skip = EmitState(start, byState, stateName, cache, path, body, ref budget, ref usedConditional, 0);
        if (skip != Verdict.None) return Decision.Of(skip);

        if (body.Count == 0) return Decision.Of(Verdict.SkipStateMachineComplex);

        var res = Decision.Of(usedConditional ? Verdict.SafeStateMachineBranch : Verdict.SafeStateMachine);
        bool hasDecls = false, hasLabels = false;
        foreach (var s in body)
        {
            if (NeedsScope(new[] { s })) hasDecls = true;
            if (s.DescendantNodesAndSelf().OfType<LabeledStatementSyntax>().Any()) hasLabels = true;
        }
        if (hasDecls || hasLabels)
        {
            var normalized = (BlockSyntax)SyntaxFactory.Block(body).NormalizeWhitespace(eol: _eol.ToString());
            res.Replacement.Add(normalized);
        }
        else
        {
            res.Replacement.AddRange(body);
        }
        res.WrapInBlock = false;
        res.ConsumePrevious = false;
        res.ConsumeLocal = stateName; // remove the declaration wherever it is in this block
        return res;
    }

    private Verdict EmitState(long state, Dictionary<long, SwitchSectionSyntax> byState, string stateName,
                              Dictionary<SwitchSectionSyntax, StateSection> cache, HashSet<long> path,
                              List<StatementSyntax> output, ref int budget, ref bool usedConditional, int depth)
    {
        if (depth > 64) return Verdict.SkipStateMachineComplex;
        if (!path.Add(state)) return Verdict.SkipStateMachineCycle;
        Verdict result = Verdict.None;
        try
        {
            if (!byState.TryGetValue(state, out var sec))
                return Verdict.SkipStateMachineEntry;

            if (!cache.TryGetValue(sec, out var info))
            {
                var skip = AnalyzeStateSection(sec, stateName, out info);
                if (skip != Verdict.None) return skip;
                cache[sec] = info;
            }

            budget += info.Body.Count + 1;
            if (budget > 5000) return Verdict.SkipStateMachineComplex;

            output.AddRange(info.Body);
            if (info.Terminal) return Verdict.None;

            if (!info.Conditional)
                return EmitState(info.Next, byState, stateName, cache, path, output,
                                 ref budget, ref usedConditional, depth + 1);

            usedConditional = true;
            var thenBody = new List<StatementSyntax>();
            var elseBody = new List<StatementSyntax>();
            result = EmitState(info.Next, byState, stateName, cache, path, thenBody,
                               ref budget, ref usedConditional, depth + 1);
            if (result != Verdict.None) return result;
            result = EmitState(info.Next2, byState, stateName, cache, path, elseBody,
                               ref budget, ref usedConditional, depth + 1);
            if (result != Verdict.None) return result;

            output.Add(SyntaxFactory.IfStatement(
                info.Condition!.WithoutTrivia(),
                SyntaxFactory.Block(thenBody),
                SyntaxFactory.ElseClause(SyntaxFactory.Block(elseBody))));
            return Verdict.None;
        }
        finally
        {
            path.Remove(state);
        }
    }

    private static bool ContainsConditionalTransition(SwitchSectionSyntax sec, string stateName)
    {
        var list = new List<StatementSyntax>(sec.Statements);
        while (list.Count == 1 && list[0] is BlockSyntax blk) list = new List<StatementSyntax>(blk.Statements);
        if (list.Count < 2 || !(list[list.Count - 1] is ContinueStatementSyntax)) return false;
        return TryParseConditionalTransition(list[list.Count - 2], stateName, out _, out _, out _);
    }

    private static Verdict AnalyzeStateSection(SwitchSectionSyntax sec, string stateName, out StateSection info)
    {
        info = new StateSection();
        var list = new List<StatementSyntax>(sec.Statements);
        while (list.Count == 1 && list[0] is BlockSyntax blk) list = new List<StatementSyntax>(blk.Statements);
        if (list.Count > 0 && list[list.Count - 1] is BreakStatementSyntax) list.RemoveAt(list.Count - 1);
        if (list.Count == 0) return Verdict.SkipStateMachineComplex;

        var last = list[list.Count - 1];
        if (last is ReturnStatementSyntax || last is ThrowStatementSyntax)
        {
            info.Terminal = true;
            info.Body.AddRange(list);
        }
        else if (last is ContinueStatementSyntax)
        {
            if (list.Count < 2) return Verdict.SkipStateMachineComplex;
            var transition = list[list.Count - 2];

            if (TryParseConditionalTransition(transition, stateName,
                    out var condition, out long whenTrue, out long whenFalse))
            {
                if (condition.ContainsDirectives) return Verdict.SkipStateMachineComplex;
                info.Conditional = true;
                info.Condition = condition;
                info.Next = whenTrue;
                info.Next2 = whenFalse;
                info.Body.AddRange(list.Take(list.Count - 2));
            }
            else if (TryParseConstTransition(transition, stateName, out long next))
            {
                info.Next = next;
                info.Body.AddRange(list.Take(list.Count - 2));
            }
            else return Verdict.SkipStateMachineComplex;
        }
        else return Verdict.SkipStateMachineComplex;

        foreach (var s in info.Body)
        {
            if (ContainsStateReference(s, stateName)) return Verdict.SkipStateMachineUse;
            var j = ScanJumps(s);
            if (j.Break || j.Continue || j.Goto) return Verdict.SkipStateMachineComplex;
        }
        return Verdict.None;
    }

    private static bool TryParseConstTransition(StatementSyntax s, string stateName, out long next)
    {
        next = 0;
        if (!(s is ExpressionStatementSyntax es)) return false;
        if (!(es.Expression is AssignmentExpressionSyntax ae) ||
            !ae.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
            !(ae.Left is IdentifierNameSyntax left) || left.Identifier.ValueText != stateName)
            return false;
        return ConstEval.TryInt(ae.Right, out next);
    }

    // state = cond ? A : B;   or   if (cond) state = A; else state = B;
    private static bool TryParseConditionalTransition(StatementSyntax s, string stateName,
                                                      out ExpressionSyntax condition, out long whenTrue,
                                                      out long whenFalse)
    {
        condition = null!;
        whenTrue = 0;
        whenFalse = 0;

        if (s is ExpressionStatementSyntax es &&
            es.Expression is AssignmentExpressionSyntax ae &&
            ae.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
            ae.Left is IdentifierNameSyntax left && left.Identifier.ValueText == stateName &&
            ConstEval.Unparen(ae.Right) is ConditionalExpressionSyntax ce &&
            ConstEval.TryInt(ce.WhenTrue, out whenTrue) &&
            ConstEval.TryInt(ce.WhenFalse, out whenFalse))
        {
            condition = ce.Condition;
            return true;
        }

        if (s is IfStatementSyntax iff && iff.Else != null)
        {
            if (!TryAssignState(TakeSingle(iff.Statement), stateName, out whenTrue)) return false;
            if (!TryAssignState(TakeSingle(iff.Else.Statement), stateName, out whenFalse)) return false;
            condition = iff.Condition;
            return true;
        }
        return false;
    }

    private static StatementSyntax TakeSingle(StatementSyntax s)
    {
        while (s is BlockSyntax b && b.Statements.Count == 1) s = b.Statements[0];
        return s;
    }

    private static bool TryAssignState(StatementSyntax s, string stateName, out long value)
    {
        value = 0;
        if (!(s is ExpressionStatementSyntax es)) return false;
        if (!(es.Expression is AssignmentExpressionSyntax ae) ||
            !ae.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
            !(ae.Left is IdentifierNameSyntax left) || left.Identifier.ValueText != stateName)
            return false;
        return ConstEval.TryInt(ae.Right, out value);
    }

    // A conditional transition moves section bodies into sibling blocks. That is only safe when
    // no section reads a local declared by a different section (the switch block used to share
    // one scope). If it does, we fall back to the linear simulator or skip.
    private static bool HasCrossSectionLocalUse(SwitchStatementSyntax sw)
    {
        var declared = new Dictionary<string, SwitchSectionSyntax>(StringComparer.Ordinal);
        foreach (var sec in sw.Sections)
            foreach (var s in sec.Statements)
                foreach (var name in DeclaredNames(s))
                    declared[name] = sec;

        if (declared.Count == 0) return false;
        foreach (var sec in sw.Sections)
            foreach (var s in sec.Statements)
                foreach (var id in s.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                    if (declared.TryGetValue(id.Identifier.ValueText, out var owner) && owner != sec)
                        return true;
        return false;
    }

    private static IEnumerable<string> DeclaredNames(SyntaxNode s)
    {
        foreach (var n in s.DescendantNodesAndSelf())
        {
            switch (n)
            {
                case VariableDeclaratorSyntax v:
                    yield return v.Identifier.ValueText;
                    break;
                case SingleVariableDesignationSyntax d:
                    yield return d.Identifier.ValueText;
                    break;
                case ForEachStatementSyntax fe:
                    yield return fe.Identifier.ValueText;
                    break;
                case LocalFunctionStatementSyntax lf:
                    yield return lf.Identifier.ValueText;
                    break;
            }
        }
    }

    private static bool ContainsStateReference(SyntaxNode node, string stateName)
        => node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Any(id => id.Identifier.ValueText == stateName);
}
