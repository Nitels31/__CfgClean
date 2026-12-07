// CfgClean v3 - conservative control-flow / constant-expression deobfuscation.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal sealed partial class CfgRewriter : CSharpSyntaxRewriter
{
    private readonly SyntaxTrivia _eol;
    private readonly CancellationToken _ct;
    private readonly Action<Verdict, SyntaxNode>? _onVerdict;
    private readonly bool _advanced;
    private readonly bool _fast;
    private readonly bool _proxy;
    private readonly bool _constLocals;
    private readonly bool _deadCode;
    private readonly bool _stateMachine;
    private readonly bool _constFold;
    private readonly bool _cleanup;
    private readonly bool _rangeFold;

    // only used in --fast mode
    private readonly HashSet<SyntaxNode>? _interesting;

    private readonly HashSet<string> _gotoLabels = new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<string, ProxyInfo> _proxies = new Dictionary<string, ProxyInfo>(StringComparer.Ordinal);

    public readonly int[] Counts = new int[Enum.GetValues(typeof(Verdict)).Length];
    public bool Changed { get; private set; }
    public int TransformCount => _transforms;
    private int _transforms;

    public CfgRewriter(SyntaxNode root, string eol, bool advanced, bool fast, bool proxy, bool constLocals,
                       bool deadCode, bool stateMachine, bool constFold, bool cleanup, bool rangeFold,
                       Action<Verdict, SyntaxNode>? onVerdict, CancellationToken ct)
        : base(visitIntoStructuredTrivia: false)
    {
        _eol = SyntaxFactory.EndOfLine(eol);
        _onVerdict = onVerdict;
        _ct = ct;
        _advanced = advanced;
        _fast = fast;
        _proxy = proxy && advanced;
        _constLocals = constLocals && advanced;
        _deadCode = deadCode;
        _stateMachine = stateMachine;
        _constFold = constFold && advanced && !fast;
        _cleanup = cleanup && advanced && !fast;
        _rangeFold = rangeFold && advanced && !fast;

        foreach (var g in root.DescendantNodes().OfType<GotoStatementSyntax>())
            if (g.CaseOrDefaultKeyword.IsKind(SyntaxKind.None) &&
                g.Expression is IdentifierNameSyntax id)
                _gotoLabels.Add(id.Identifier.ValueText);

        if (_proxy) CollectProxies(root);

        if (fast)
        {
            _interesting = new HashSet<SyntaxNode>();
            foreach (var w in root.DescendantNodes().OfType<WhileStatementSyntax>())
            {
                if (!IsTrueLoop(w)) continue;
                for (SyntaxNode? n = w; n != null && _interesting.Add(n); n = n.Parent) { }
            }
        }
    }

    public override SyntaxNode? Visit(SyntaxNode? node)
    {
        if (node == null) return null;
        _ct.ThrowIfCancellationRequested();
        if (_fast && _interesting != null && !_interesting.Contains(node)) return node;
        return base.Visit(node);
    }

    private static bool IsTrueLoop(WhileStatementSyntax w)
        => w.Statement is BlockSyntax && ConstEval.TryBool(w.Condition, out bool b) && b;

    private void Bump(Verdict v, SyntaxNode n)
    {
        Counts[(int)v]++;
        _onVerdict?.Invoke(v, n);
        if (++_transforms > Program.MaxTransformsPerFile)
            throw new SafetyAbortException("transform budget exceeded (" + Program.MaxTransformsPerFile + ")");
    }

    // ------------------------------------------------------------------ block / section
    public override SyntaxNode? VisitBlock(BlockSyntax node)
    {
        if (!_advanced && !_fast) return base.VisitBlock(node);

        var list = ProcessStatements(node.Statements, false, out bool modified);
        var result = modified ? node.WithStatements(list) : node;

        if (_constLocals && _advanced && !node.ContainsDirectives)
        {
            if (TrySubstituteConstLocals(result, out var replaced))
            {
                result = replaced;
                modified = true;

                // Substitution can expose new constant conditions (e.g. "if (flag)" -> "if (true)"),
                // so simplify the block one more time.
                var list2 = ProcessStatements(result.Statements, false, out bool m2);
                if (m2)
                {
                    result = result.WithStatements(list2);
                    modified = true;
                }
            }
        }

        // Method bodies additionally get value-range folding, which proves guards like
        // `v >= 10` from an enclosing `v >= 8` plus the intervening `v += 9`.
        if (_advanced && !_fast &&
            (node.Parent is BaseMethodDeclarationSyntax ||
             node.Parent is AccessorDeclarationSyntax ||
             node.Parent is LocalFunctionStatementSyntax))
        {
            if (_rangeFold && TryFoldRanges(result, out var ranged))
            {
                result = ranged;
                modified = true;
            }
        }

        if (_cleanup && TryDropTrailingJump(result, result.Statements, out var trimmed))
        {
            result = result.WithStatements(trimmed);
            modified = true;
        }

        if (modified) Changed = true;
        return result;
    }

    public override SyntaxNode? VisitSwitchSection(SwitchSectionSyntax node)
    {
        if (!_advanced && !_fast) return base.VisitSwitchSection(node);
        var list = ProcessStatements(node.Statements, true, out bool modified);
        if (modified) Changed = true;
        return modified ? node.WithStatements(list) : node;
    }

    private SyntaxList<StatementSyntax> ProcessStatements(SyntaxList<StatementSyntax> list, bool inSection, out bool modified)
    {
        _ct.ThrowIfCancellationRequested();
        modified = false;
        var result = new List<StatementSyntax>(list.Count);
        var output = new List<StatementSyntax>();

        for (int i = 0; i < list.Count; i++)
        {
            var raw = list[i];
            var stmt = (StatementSyntax)(Visit(raw) ?? raw);
            if (!ReferenceEquals(stmt, raw)) modified = true;

            output.Clear();
            bool leadingSwitch = raw is SwitchStatementSyntax rsw && IsLeadingSwitchOfTrueLoop(rsw);
            SimplifyStatement(stmt, result, output, inSection, list, i, leadingSwitch);
            if (output.Count != 1 || !ReferenceEquals(output[0], stmt)) modified = true;
            foreach (var s in output) result.Add(s);
        }

        if (RemoveDeadCode(result)) modified = true;
        if (_cleanup && RemoveEmpties(result, inSection)) modified = true;
        if (_constFold && FoldBoolReturns(result)) modified = true;
        if (_cleanup && CleanupLabelsAndGotos(result)) modified = true;

        if (inSection && result.Count == 0)
        {
            var empty = SyntaxFactory.EmptyStatement();
            if (list.Count > 0)
            {
                var triv = list[list.Count - 1];
                empty = empty.WithLeadingTrivia(triv.GetLeadingTrivia())
                             .WithTrailingTrivia(triv.GetTrailingTrivia());
            }
            result.Add(empty);
            modified = true;
        }

        return result.Count == list.Count && !modified ? list : SyntaxFactory.List(result);
    }

    // ------------------------------------------------------------------ per-statement
    private void SimplifyStatement(StatementSyntax stmt, List<StatementSyntax> result,
                                   List<StatementSyntax> output, bool inSection,
                                   SyntaxList<StatementSyntax> parentList, int index, bool leadingSwitch)
    {
        switch (stmt)
        {
            case EmptyStatementSyntax _:
                if (_cleanup) { Bump(Verdict.SafeEmpty, stmt); Changed = true; return; }
                output.Add(stmt);
                return;

            case BlockSyntax b when b.Statements.Count == 0:
                if (_cleanup) { Bump(Verdict.SafeEmpty, stmt); Changed = true; return; }
                output.Add(stmt);
                return;

            case ExpressionStatementSyntax es when _constFold && TryGetSelfAssignment(es.Expression, out _):
                Bump(Verdict.SafeIdentityFold, stmt); Changed = true; return;

            case ExpressionStatementSyntax es when TryDropEmptyProxyCall(es):
                Bump(Verdict.SafeProxyInline, stmt); Changed = true; return;

            case IfStatementSyntax iff:
                if (TrySimplifyIf(iff, output)) { Changed = true; return; }
                output.Add(iff);
                return;

            case WhileStatementSyntax w:
                {
                    if (_constFold && ConstEval.TryBool(w.Condition, out bool wcond) && !wcond)
                    {
                        if (_gotoLabels.Count > 0 && HasTargetedLabel(w)) { output.Add(w); return; }
                        Bump(Verdict.SafeConstCondition, w);
                        Changed = true;
                        return; // while(false) never runs
                    }
                    if (!_stateMachine) { output.Add(w); return; }
                    var d = DecideWhile(w, result.Count > 0 ? result[result.Count - 1] : null, parentList, index);
                    if (d.Verdict == Verdict.SafeNoOp || d.Verdict == Verdict.SafeUnwrap ||
                        d.Verdict == Verdict.SafeStateMachine ||
                        d.Verdict == Verdict.SafeStateMachineBranch ||
                        d.Verdict == Verdict.SafeWhileOnce)
                    {
                        Bump(d.Verdict, w);
                        if (d.ConsumePrevious && result.Count > 0) result.RemoveAt(result.Count - 1);
                        if (d.ConsumeLocal != null)
                        {
                            for (int k = result.Count - 1; k >= 0; k--)
                            {
                                if (result[k] is LocalDeclarationStatementSyntax dl &&
                                    dl.Declaration.Variables.Count == 1 &&
                                    dl.Declaration.Variables[0].Identifier.ValueText == d.ConsumeLocal)
                                { result.RemoveAt(k); break; }
                            }
                        }
                        Splice(output, w, d);
                        Changed = true;
                        return;
                    }
                    if (d.Verdict != Verdict.None) Bump(d.Verdict, w);
                    output.Add(w);
                    return;
                }

            case DoStatementSyntax d:
                if (_constFold && TrySimplifyDo(d, output)) { Changed = true; return; }
                output.Add(d);
                return;

            case SwitchStatementSyntax sw:
                if (leadingSwitch) { output.Add(sw); return; }
                if (_constFold && TrySimplifyConstSwitch(sw, out var repl))
                {
                    Bump(Verdict.SafeConstSwitch, sw);
                    output.AddRange(repl);
                    TransferTrivia(output, sw, repl.Count);
                    Changed = true;
                    return;
                }
                output.Add(sw);
                return;

            default:
                output.Add(stmt);
                return;
        }
    }

    private static void TransferTrivia(List<StatementSyntax> output, StatementSyntax original, int count)
    {
        if (count <= 0 || output.Count < count) return;
        int start = output.Count - count;
        output[start] = output[start].WithLeadingTrivia(
            original.GetLeadingTrivia().AddRange(output[start].GetLeadingTrivia()));
        output[output.Count - 1] = output[output.Count - 1].WithTrailingTrivia(
            output[output.Count - 1].GetTrailingTrivia().AddRange(original.GetTrailingTrivia()));
    }

    private bool IsLeadingSwitchOfTrueLoop(SwitchStatementSyntax sw)
    {
        if (!(sw.Parent is BlockSyntax b) || !(b.Parent is WhileStatementSyntax w)) return false;
        if (!IsTrueLoop(w)) return false;
        foreach (var s in b.Statements)
        {
            if (s is EmptyStatementSyntax) continue;
            if (ConstEval.IsDeadIf(s)) continue;
            return ReferenceEquals(s, sw);
        }
        return false;
    }

    // ------------------------------------------------------------------ if / do
    private bool TrySimplifyIf(IfStatementSyntax iff, List<StatementSyntax> output)
    {
        if (_fast) return false;
        if (iff.ContainsDirectives) return false;
        if (_gotoLabels.Count > 0 && HasTargetedLabel(iff)) return false;

        if (!ConstEval.TryBool(iff.Condition, out bool cond))
        {
            if (!_cleanup) return false;
            // drop an empty branch, but only when the condition is pure
            bool thenEmpty = IsEmpty(iff.Statement);
            bool elseEmpty = iff.Else == null || IsEmpty(iff.Else.Statement);
            if (thenEmpty && elseEmpty)
            {
                if (!ConstEval.IsPure(iff.Condition)) return false;
                Bump(Verdict.SafeEmpty, iff);
                return true; // output nothing
            }
            if (thenEmpty)
            {
                if (!ConstEval.IsPure(iff.Condition)) return false;
                var elseStmt = iff.Else!.Statement;
                EmitBranch(output, elseStmt, iff);
                Bump(Verdict.SafeConstCondition, iff);
                return true;
            }
            if (elseEmpty && iff.Else != null)
            {
                output.Add(iff.WithElse(null).WithTriviaFrom(iff));
                Bump(Verdict.SafeEmpty, iff);
                return true;
            }
            // if (c) { ...; return; } else { ... } ->  if (c) { ...; return; }  { ... }
            if (TryFlattenElse(iff, output)) return true;
            return false;
        }

        var branch = cond ? iff.Statement : iff.Else?.Statement;
        if (!_constFold) return false;
        if (branch == null || IsEmpty(branch)) { Bump(Verdict.SafeConstCondition, iff); return true; }
        EmitBranch(output, branch, iff);
        Bump(Verdict.SafeConstCondition, iff);
        return true;
    }

    private static bool IsEmpty(StatementSyntax? s)
        => s == null || s is EmptyStatementSyntax || (s is BlockSyntax b && b.Statements.All(x => x is EmptyStatementSyntax));

    private void EmitBranch(List<StatementSyntax> output, StatementSyntax branch, StatementSyntax original)
    {
        int before = output.Count;
        if (branch is BlockSyntax blk)
        {
            if (blk.Statements.Count == 0) return;
            if (NeedsScope(blk.Statements) ||
                blk.DescendantNodes().OfType<LabeledStatementSyntax>().Any())
                output.Add(blk);
            else
                foreach (var s in blk.Statements) output.Add(s);
        }
        else if (NeedsScope(new[] { branch }))
        {
            output.Add(SyntaxFactory.Block(branch));
        }
        else
        {
            output.Add(branch);
        }
        TransferTrivia(output, original, output.Count - before);
    }

    private bool TrySimplifyDo(DoStatementSyntax d, List<StatementSyntax> output)
    {
        if (!_constFold) return false;
        if (d.ContainsDirectives) return false;
        if (!ConstEval.TryBool(d.Condition, out bool cond) || cond) return false;

        var j = ScanJumps(d.Statement);
        if (j.Break || j.Continue || j.Goto) return false;

        if (IsEmpty(d.Statement)) { Bump(Verdict.SafeDoWhileFalse, d); return true; }
        if (d.Statement is BlockSyntax blk)
        {
            output.Add(blk.WithTriviaFrom(d));
        }
        else
        {
            output.Add(SyntaxFactory.Block(d.Statement).WithTriviaFrom(d));
        }
        Bump(Verdict.SafeDoWhileFalse, d);
        return true;
    }

    // ------------------------------------------------------------------ constant switch (outside while)
    private bool TrySimplifyConstSwitch(SwitchStatementSyntax sw, out List<StatementSyntax> repl)
    {
        repl = new List<StatementSyntax>();
        if (!_constFold) return false;
        if (sw.ContainsDirectives) return false;
        if (_gotoLabels.Count > 0 && HasTargetedLabel(sw)) return false;
        if (!ConstEval.TryInt(sw.Expression, out long selector)) return false;

        SwitchSectionSyntax? selected = null, deflt = null;
        foreach (var sec in sw.Sections)
            foreach (var label in sec.Labels)
            {
                if (label is CaseSwitchLabelSyntax cl)
                {
                    if (!ConstEval.TryInt(cl.Value, out long cv)) return false;
                    if (cv == selector) selected = sec;
                }
                else if (label is DefaultSwitchLabelSyntax) deflt = sec;
                else return false;
            }

        var chosen = selected ?? deflt;
        if (chosen == null) return true; // no match, no default -> switch is a no-op

        var secList = new List<StatementSyntax>(chosen.Statements);
        while (secList.Count == 1 && secList[0] is BlockSyntax b) secList = new List<StatementSyntax>(b.Statements);
        if (secList.Count > 0 && secList[secList.Count - 1] is BreakStatementSyntax) secList.RemoveAt(secList.Count - 1);

        foreach (var s in secList)
        {
            if (s is EmptyStatementSyntax || ConstEval.IsDeadIf(s)) continue;
            if (s is ReturnStatementSyntax || s is ThrowStatementSyntax) { repl.Add(s); break; }
            if (s is BreakStatementSyntax) { repl.Clear(); return false; }
            if (s is ContinueStatementSyntax) { repl.Add(s); break; }
            var j = ScanJumps(s);
            if (j.Break || j.Continue || j.Goto) { repl.Clear(); return false; }
            repl.Add(s);
        }

        if (UsesForeignDeclaration(sw, chosen, repl)) { repl.Clear(); return false; }
        if (NeedsScope(repl))
        {
            var blk = (BlockSyntax)SyntaxFactory.Block(repl).NormalizeWhitespace(eol: _eol.ToString());
            repl = new List<StatementSyntax> { blk };
        }
        return true;
    }

    // ------------------------------------------------------------------ while(true) decision
    private Decision DecideWhile(WhileStatementSyntax loop, StatementSyntax? prev,
                                 SyntaxList<StatementSyntax> parentList, int parentIndex)
    {
        if (!IsTrueLoop(loop)) return Decision.Of(Verdict.None);
        if (loop.ContainsDirectives) return Decision.Of(Verdict.SkipDirectives);
        if (_gotoLabels.Count > 0 && HasTargetedLabel(loop)) return Decision.Of(Verdict.SkipLabelOrGoto);

        var stmts = ((BlockSyntax)loop.Statement).Statements;
        int idx = 0;
        while (idx < stmts.Count && ConstEval.IsDeadIf(stmts[idx])) idx++;
        if (idx >= stmts.Count || !(stmts[idx] is SwitchStatementSyntax sw))
        {
            var single = TrySinglePassLoop(loop, stmts);
            return single ?? Decision.Of(Verdict.SkipNotSwitch);
        }

        if (ConstEval.TryInt(sw.Expression, out long selector))
            return UnwrapConstantLoop(loop, sw, selector, idx, stmts);

        if (sw.Expression is IdentifierNameSyntax id)
            return DecideStateMachine(loop, sw, id.Identifier.ValueText, idx, stmts, prev, parentList, parentIndex);

        return Decision.Of(Verdict.SkipVariable);
    }

    private Decision UnwrapConstantLoop(WhileStatementSyntax loop, SwitchStatementSyntax sw,
                                        long selector, int idx, SyntaxList<StatementSyntax> stmts)
    {
        SwitchSectionSyntax? selected = null, deflt = null;
        foreach (var sec in sw.Sections)
            foreach (var label in sec.Labels)
            {
                if (label is CaseSwitchLabelSyntax cl)
                {
                    if (!ConstEval.TryInt(cl.Value, out long cv)) return Decision.Of(Verdict.SkipUnknownLabel);
                    if (cv == selector) selected = sec;
                }
                else if (label is DefaultSwitchLabelSyntax) deflt = sec;
                else return Decision.Of(Verdict.SkipUnknownLabel);
            }
        var chosen = selected ?? deflt;

        var eff = new List<StatementSyntax>();
        bool exited = false;

        if (chosen != null)
        {
            var sec = new List<StatementSyntax>(chosen.Statements);
            while (sec.Count == 1 && sec[0] is BlockSyntax blk) sec = new List<StatementSyntax>(blk.Statements);
            if (sec.Count > 0 && sec[sec.Count - 1] is BreakStatementSyntax) sec.RemoveAt(sec.Count - 1);

            foreach (var s in sec)
            {
                var v = Take(s, true, eff, ref exited);
                if (v != Verdict.None) return Decision.Of(v);
                if (exited) break;
            }
        }

        if (!exited)
        {
            for (int i = idx + 1; i < stmts.Count; i++)
            {
                var v = Take(stmts[i], false, eff, ref exited);
                if (v != Verdict.None) return Decision.Of(v);
                if (exited) break;
            }
        }

        if (!exited) return Decision.Of(Verdict.SkipNoExit);
        if (sw.Sections.Count > 1 && UsesForeignDeclaration(sw, chosen, eff))
            return Decision.Of(Verdict.SkipScope);
        if (eff.Count == 0) return Decision.Of(Verdict.SafeNoOp);

        var res = Decision.Of(Verdict.SafeUnwrap);
        res.Replacement.AddRange(eff);
        res.WrapInBlock = NeedsScope(eff);
        return res;
    }

    private static Verdict Take(StatementSyntax s, bool inSection, List<StatementSyntax> eff, ref bool exited)
    {
        if (s is EmptyStatementSyntax || ConstEval.IsDeadIf(s)) return Verdict.None;

        if (s is ReturnStatementSyntax || s is ThrowStatementSyntax)
        { eff.Add(s); exited = true; return Verdict.None; }

        if (s is BreakStatementSyntax)
        {
            if (inSection) return Verdict.SkipComplexJump;
            exited = true; return Verdict.None;
        }
        if (s is ContinueStatementSyntax) return Verdict.SkipInfinite;

        var j = ScanJumps(s);
        if (j.Goto) return Verdict.SkipLabelOrGoto;
        if (j.Continue) return Verdict.SkipInfinite;
        if (j.Break) return Verdict.SkipComplexJump;

        eff.Add(s);
        return Verdict.None;
    }

    private struct Jumps { public bool Break, Continue, Goto; }

    private static Jumps ScanJumps(SyntaxNode root)
    {
        var j = new Jumps();
        var stack = new Stack<(SyntaxNode Node, bool InLoop, bool InBreakable)>();
        stack.Push((root, false, false));
        while (stack.Count > 0)
        {
            var (n, inLoop, inBr) = stack.Pop();
            if (n is BreakStatementSyntax) { if (!inBr) j.Break = true; continue; }
            if (n is ContinueStatementSyntax) { if (!inLoop) j.Continue = true; continue; }
            if (n is GotoStatementSyntax || n is LabeledStatementSyntax) { j.Goto = true; continue; }
            if (n is AnonymousFunctionExpressionSyntax || n is LocalFunctionStatementSyntax) continue;

            bool l = inLoop, b = inBr;
            if (n is WhileStatementSyntax || n is DoStatementSyntax || n is ForStatementSyntax ||
                n is CommonForEachStatementSyntax) { l = true; b = true; }
            else if (n is SwitchStatementSyntax) b = true;

            foreach (var c in n.ChildNodes()) stack.Push((c, l, b));
        }
        return j;
    }

    private static bool UsesForeignDeclaration(SwitchStatementSyntax sw, SwitchSectionSyntax? chosen, List<StatementSyntax> eff)
    {
        HashSet<string>? foreign = null;
        foreach (var sec in sw.Sections)
        {
            if (sec == chosen) continue;
            foreach (var s in sec.Statements)
            {
                if (s is LocalDeclarationStatementSyntax ld)
                {
                    foreign ??= new HashSet<string>();
                    foreach (var v in ld.Declaration.Variables) foreign.Add(v.Identifier.ValueText);
                }
                else if (s is LocalFunctionStatementSyntax lf)
                {
                    foreign ??= new HashSet<string>();
                    foreign.Add(lf.Identifier.ValueText);
                }
                if (s is ExpressionStatementSyntax || s is LocalDeclarationStatementSyntax)
                    foreach (var des in s.DescendantNodes().OfType<SingleVariableDesignationSyntax>())
                    {
                        foreign ??= new HashSet<string>();
                        foreign.Add(des.Identifier.ValueText);
                    }
            }
        }
        if (foreign == null) return false;
        foreach (var s in eff)
            foreach (var id in s.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                if (foreign.Contains(id.Identifier.ValueText)) return true;
        return false;
    }

    private static bool NeedsScope(IEnumerable<StatementSyntax> eff)
    {
        foreach (var s in eff)
        {
            if (s is LocalDeclarationStatementSyntax || s is LocalFunctionStatementSyntax) return true;
            if (s.DescendantNodes().Any(n => n is DeclarationExpressionSyntax || n is SingleVariableDesignationSyntax))
                return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ splice / dead code
    private void Splice(List<StatementSyntax> output, WhileStatementSyntax w, Decision d)
    {
        var eff = d.Replacement;
        if (eff.Count == 0) return;

        var wLead = w.GetLeadingTrivia();
        var indent = new List<SyntaxTrivia>();
        if (wLead.Count > 0 && wLead[wLead.Count - 1].IsKind(SyntaxKind.WhitespaceTrivia))
            indent.Add(wLead[wLead.Count - 1]);

        if (d.WrapInBlock)
        {
            var inner = new List<StatementSyntax>(eff);
            var last = inner[inner.Count - 1];
            if (!HasEol(last.GetTrailingTrivia()))
                inner[inner.Count - 1] = last.WithTrailingTrivia(last.GetTrailingTrivia().Add(_eol));

            var open = SyntaxFactory.Token(SyntaxKind.OpenBraceToken)
                .WithLeadingTrivia(wLead).WithTrailingTrivia(_eol);
            var close = SyntaxFactory.Token(SyntaxKind.CloseBraceToken)
                .WithLeadingTrivia(indent).WithTrailingTrivia(w.GetTrailingTrivia());
            output.Add(SyntaxFactory.Block(open, SyntaxFactory.List(inner), close));
            return;
        }

        for (int i = 0; i < eff.Count; i++)
        {
            var s = eff[i];
            var lead = new List<SyntaxTrivia>();
            if (i == 0) lead.AddRange(wLead); else lead.AddRange(indent);
            foreach (var t in s.GetLeadingTrivia())
                if (t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia))
                { lead.Add(t); lead.Add(_eol); lead.AddRange(indent); }

            var trail = new List<SyntaxTrivia>(s.GetTrailingTrivia());
            if (i == eff.Count - 1 && !trail.Any(x => x.IsKind(SyntaxKind.EndOfLineTrivia)))
                trail.AddRange(w.GetTrailingTrivia());

            output.Add(s.WithLeadingTrivia(lead).WithTrailingTrivia(trail));
        }
    }

    private static bool HasEol(SyntaxTriviaList t) => t.Any(x => x.IsKind(SyntaxKind.EndOfLineTrivia));

    private bool HasTargetedLabel(SyntaxNode node)
    {
        foreach (var ls in node.DescendantNodesAndSelf().OfType<LabeledStatementSyntax>())
            if (_gotoLabels.Contains(ls.Identifier.ValueText)) return true;
        return false;
    }

    private bool RemoveDeadCode(List<StatementSyntax> list)
    {
        if (!_deadCode) return false;
        bool dead = false;
        int w = 0;
        for (int r = 0; r < list.Count; r++)
        {
            var s = list[r];
            var label = s as LabeledStatementSyntax;
            bool targeted = label != null && _gotoLabels.Contains(label.Identifier.ValueText);
            bool localFunc = s is LocalFunctionStatementSyntax;

            if (dead && !localFunc && !targeted)
            {
                Bump(Verdict.SafeDeadCode, s);
                continue;
            }

            list[w++] = s;
            dead = false;
            if (localFunc) dead = false;
            else if (label != null) dead = IsTerminator(label.Statement);
            else dead = IsTerminator(s);
        }
        if (w != list.Count)
        {
            list.RemoveRange(w, list.Count - w);
            return true;
        }
        return false;
    }

    private static bool IsTerminator(StatementSyntax? s)
    {
        switch (s)
        {
            case ReturnStatementSyntax _:
            case ThrowStatementSyntax _:
            case BreakStatementSyntax _:
            case ContinueStatementSyntax _:
            case GotoStatementSyntax _:
                return true;
            case BlockSyntax b:
                return b.Statements.Count > 0 && IsTerminator(b.Statements[b.Statements.Count - 1]);
            case YieldStatementSyntax y:
                return y.IsKind(SyntaxKind.YieldBreakStatement);
        }
        return false;
    }

    private bool RemoveEmpties(List<StatementSyntax> list, bool inSection)
    {
        int w = 0;
        bool changed = false;
        for (int r = 0; r < list.Count; r++)
        {
            var s = list[r];
            if (s is EmptyStatementSyntax) { changed = true; continue; }
            if (s is BlockSyntax b && b.Statements.Count == 0) { changed = true; continue; }
            list[w++] = s;
        }
        if (w != list.Count)
        {
            list.RemoveRange(w, list.Count - w);
            changed = true;
        }
        if (inSection && list.Count == 0)
            list.Add(SyntaxFactory.EmptyStatement());
        return changed;
    }
}

internal sealed class SafetyAbortException : Exception
{
    public SafetyAbortException(string message) : base(message) { }
}
