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
    private readonly bool _specialDeadCode;
    private readonly bool _mergeDecls;
    private readonly bool _stateMachine;
    private readonly bool _constFold;
    private readonly bool _cleanup;
    private readonly bool _rangeFold;
    private readonly bool _constCondition;
    private readonly bool _constSwitch;
    private readonly bool _identityFold;
    private readonly bool _boolFold;
    private readonly bool _constFields;
    private readonly bool _emptyRemoval;
    private readonly bool _thisRemoval;
    private readonly bool _elseFlatten;
    private readonly bool _trailingJumps;
    private readonly bool _gotoCleanup;
    private readonly bool _unwrapLoops;
    private readonly bool _stripDebugLog;
    private readonly bool _removeEmptyUnityCallbacks;

    // only used in --fast mode
    private readonly HashSet<SyntaxNode>? _interesting;

    private readonly HashSet<string> _gotoLabels = new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<string, ProxyInfo> _proxies = new Dictionary<string, ProxyInfo>(StringComparer.Ordinal);

    public readonly int[] Counts = new int[Enum.GetValues<Verdict>().Length];
    public bool Changed { get; private set; }
    public int TransformCount => _transforms;
    private int _transforms;

    private readonly int _maxTransformsPerFile;

    public CfgRewriter(SyntaxNode root, TransformOptions options)
        : base(visitIntoStructuredTrivia: false)
    {
        _eol = SyntaxFactory.EndOfLine(options.Eol);
        _onVerdict = options.OnVerdict;
        _ct = options.CancellationToken;
        _maxTransformsPerFile = options.MaxTransformsPerFile;
        _advanced = options.Advanced;
        _fast = options.Fast;
        _proxy = options.Proxy && options.Advanced;
        _constLocals = options.ConstLocals && options.Advanced;
        _deadCode = options.DeadCode;
        _specialDeadCode = options.UnitySpecialDeadCode && _deadCode;
        _mergeDecls = options.MergeDeclarations && _advanced && !_fast;
        _stateMachine = options.StateMachine;
        _constFold = options.ConstFolding && options.Advanced && !options.Fast;
        _cleanup = options.Cleanup && options.Advanced && !options.Fast;
        _rangeFold = options.RangeFolding && options.Advanced && !options.Fast;
        _constCondition = options.ConstCondition && _constFold;
        _constSwitch = options.ConstSwitch && _constFold;
        _identityFold = options.IdentityFold && _constFold;
        _boolFold = options.BoolFold && _constFold;
        _constFields = options.ConstFields && _constFold;
        _emptyRemoval = options.EmptyRemoval && _cleanup;
        _thisRemoval = options.ThisRemoval && _cleanup;
        _elseFlatten = options.ElseFlatten && _cleanup;
        _trailingJumps = options.TrailingJumps && _cleanup;
        _gotoCleanup = options.GotoCleanup && _cleanup;
        _unwrapLoops = options.UnwrapLoops && _stateMachine;
        _stripDebugLog = options.StripDebugLog && _advanced && !options.Fast;
        _removeEmptyUnityCallbacks = options.RemoveEmptyUnityCallbacks && _advanced && !options.Fast;

        int scanned = 0;
        foreach (var n in root.DescendantNodes())
        {
            // The constructor scans run before any Visit() cancellation check, so poll here:
            // a cancelled file must stop instead of grinding through whole-tree scans.
            if ((++scanned & 0x3FF) == 0) _ct.ThrowIfCancellationRequested();
            if (n is GotoStatementSyntax g &&
                g.CaseOrDefaultKeyword.IsKind(SyntaxKind.None) &&
                g.Expression is IdentifierNameSyntax id)
                _gotoLabels.Add(id.Identifier.ValueText);
        }

        if (_proxy) CollectProxies(root);

        if (_fast)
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
        if (++_transforms > _maxTransformsPerFile)
            throw new SafetyAbortException("transform budget exceeded (" + _maxTransformsPerFile + ")");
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

        if (_trailingJumps && TryDropTrailingJump(result, result.Statements, out var trimmed))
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

        if (MergeSameTypeDeclarations(result)) modified = true;
        if (RemoveDeadCode(result)) modified = true;
        if (_emptyRemoval && RemoveEmpties(result, inSection)) modified = true;
        if (_boolFold && FoldBoolReturns(result)) modified = true;
        if (_gotoCleanup && CleanupLabelsAndGotos(result)) modified = true;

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
                if (_emptyRemoval) { Bump(Verdict.SafeEmpty, stmt); Changed = true; return; }
                output.Add(stmt);
                return;

            case BlockSyntax b when b.Statements.Count == 0:
                if (_emptyRemoval) { Bump(Verdict.SafeEmpty, stmt); Changed = true; return; }
                output.Add(stmt);
                return;

            case ExpressionStatementSyntax es when TrySplitChainAssignment(es, output):
                Bump(Verdict.SafeChainSplit, stmt); Changed = true; return;

            case ExpressionStatementSyntax es when _identityFold && TryGetSelfAssignment(es.Expression, out _):
                Bump(Verdict.SafeIdentityFold, stmt); Changed = true; return;

            case ExpressionStatementSyntax es when TryDropEmptyProxyCall(es):
                Bump(Verdict.SafeProxyInline, stmt); Changed = true; return;

            case ExpressionStatementSyntax es when _stripDebugLog && TryStripDebugLog(es):
                Bump(Verdict.SafeStripDebugLog, stmt); Changed = true; return;

            case IfStatementSyntax iff:
                if (TrySimplifyIf(iff, output)) { Changed = true; return; }
                output.Add(iff);
                return;

            case WhileStatementSyntax w:
                {
                    if (_constCondition && ConstEval.TryBool(w.Condition, out bool wcond) && !wcond)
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
                if (_constCondition && TrySimplifyDo(d, output)) { Changed = true; return; }
                output.Add(d);
                return;

            case SwitchStatementSyntax sw:
                if (leadingSwitch) { output.Add(sw); return; }
                if (_constSwitch && TrySimplifyConstSwitch(sw, out var repl))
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

    // a = (b = (c = expr));  ->  c = expr; b = c; a = b;
    // Only plain identifier targets (their evaluation has no side effects) and distinct
    // names, so the original right-to-left order and implicit conversions are preserved.
    // Splitting lets the later const-local/range passes see every assignment on its own.
    private bool TrySplitChainAssignment(ExpressionStatementSyntax es, List<StatementSyntax> output)
    {
        if (!_cleanup || !_advanced || _fast) return false;
        if (!(es.Expression is AssignmentExpressionSyntax top) ||
            !top.IsKind(SyntaxKind.SimpleAssignmentExpression)) return false;

        var targets = new List<string>();
        var targetIds = new List<IdentifierNameSyntax>();
        AssignmentExpressionSyntax current = top;
        ExpressionSyntax rhs;
        while (true)
        {
            if (!(current.Left is IdentifierNameSyntax id)) return false;
            targets.Add(id.Identifier.ValueText);
            targetIds.Add(id);
            var right = ConstEval.Unparen(current.Right);
            if (right is AssignmentExpressionSyntax next &&
                next.IsKind(SyntaxKind.SimpleAssignmentExpression))
            {
                current = next;
                continue;
            }
            rhs = current.Right;
            break;
        }
        if (targets.Count < 2) return false;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string t in targets)
            if (!seen.Add(t)) return false;

        // Splitting re-reads every intermediate target (`A = B;` reads B), so each
        // target must be a plain local/parameter/field. A property target would
        // gain an extra getter call and could observe a different value.
        foreach (var idNode in targetIds)
            if (!TryGetDeclaredValueType(idNode, out _)) return false;

        for (int i = targets.Count - 1; i >= 0; i--)
        {
            ExpressionSyntax value = i == targets.Count - 1
                ? rhs
                : (ExpressionSyntax)SyntaxFactory.IdentifierName(targets[i + 1]);
            var assign = SyntaxFactory.AssignmentExpression(
                SyntaxKind.SimpleAssignmentExpression,
                SyntaxFactory.IdentifierName(targets[i]), value);
            output.Add(SyntaxFactory.ExpressionStatement(assign));
        }
        TransferTrivia(output, es, output.Count);
        return true;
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

    private static bool IsLeadingSwitchOfTrueLoop(SwitchStatementSyntax sw)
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
            if (!_emptyRemoval && !_elseFlatten) return false;
            // drop an empty branch, but only when the condition is pure
            bool thenEmpty = IsEmpty(iff.Statement);
            bool elseEmpty = iff.Else == null || IsEmpty(iff.Else.Statement);
            if (_emptyRemoval && thenEmpty && elseEmpty)
            {
                if (!ConstEval.IsPure(iff.Condition, IsPureIdentifier, ResolvePureIdentifierType)) return false;
                Bump(Verdict.SafeEmpty, iff);
                return true; // output nothing
            }
            if (_emptyRemoval && thenEmpty)
            {
                // if (c) { } else B  ->  if (!c) B. The condition is still evaluated
                // exactly once, so even an impure condition (property, call) is safe here.
                output.Add(iff.WithCondition(Negate(iff.Condition))
                               .WithStatement(iff.Else!.Statement)
                               .WithElse(null)
                               .WithTriviaFrom(iff));
                Bump(Verdict.SafeEmpty, iff);
                return true;
            }
            if (_emptyRemoval && elseEmpty && iff.Else != null)
            {
                output.Add(iff.WithElse(null).WithTriviaFrom(iff));
                Bump(Verdict.SafeEmpty, iff);
                return true;
            }
            // if (c) { ...; return; } else { ... } ->  if (c) { ...; return; }  { ... }
            if (_elseFlatten && TryFlattenElse(iff, output)) return true;
            return false;
        }

        var branch = cond ? iff.Statement : iff.Else?.Statement;
        if (!_constCondition) return false;
        if (branch == null || IsEmpty(branch)) { Bump(Verdict.SafeConstCondition, iff); return true; }
        EmitBranch(output, branch, iff);
        Bump(Verdict.SafeConstCondition, iff);
        return true;
    }

    private static bool IsEmpty(StatementSyntax? s)
        => s == null || s is EmptyStatementSyntax || (s is BlockSyntax b && b.Statements.All(x => x is EmptyStatementSyntax));

    private static void EmitBranch(List<StatementSyntax> output, StatementSyntax branch, StatementSyntax original)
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
        if (!_constCondition) return false;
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
        if (!_constSwitch) return false;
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
            if (!_unwrapLoops) return Decision.Of(Verdict.None);
            var single = TrySinglePassLoop(loop, stmts);
            return single ?? Decision.Of(Verdict.SkipNotSwitch);
        }

        if (ConstEval.TryInt(sw.Expression, out long selector))
            return _unwrapLoops ? UnwrapConstantLoop(loop, sw, selector, idx, stmts) : Decision.Of(Verdict.None);

        if (sw.Expression is IdentifierNameSyntax id)
            return DecideStateMachine(loop, sw, id.Identifier.ValueText, idx, stmts, prev, parentList, parentIndex);

        return Decision.Of(Verdict.SkipVariable);
    }

    private static Decision UnwrapConstantLoop(WhileStatementSyntax loop, SwitchStatementSyntax sw,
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
                // DeclaredNames scans the whole subtree, so out-vars and
                // deconstruction variables in nested statements (e.g. an `if`
                // condition) of other sections are collected too.
                foreach (var name in DeclaredNames(s))
                {
                    foreign ??= new HashSet<string>();
                    foreign.Add(name);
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

    // int a = Foo(); int b = Bar();  ->  int a = Foo(), b = Bar();
    // Only consecutive declarations with the exact same type text, at most 7 declarators
    // per merged declaration. Barriers: modifiers (const), using/ref declarations, var,
    // int/bool constant initializers (left for const-local substitution), and any
    // initializer referencing a variable of the merged group (binding safety).
    private bool MergeSameTypeDeclarations(List<StatementSyntax> list)
    {
        if (!_mergeDecls) return false;
        bool changed = false;
        int i = 0;
        while (i < list.Count)
        {
            if (!IsMergeableDecl(list[i], out string typeText, out var firstDecls))
            {
                i++;
                continue;
            }

            var group = new List<VariableDeclaratorSyntax>(firstDecls);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in group) names.Add(d.Identifier.ValueText);
            int groupStatements = 1;
            int j = i + 1;
            while (j < list.Count && group.Count < 7 &&
                   IsMergeableDecl(list[j], out string t2, out var d2) && t2 == typeText &&
                   group.Count + d2.Count <= 7)
            {
                var combined = new HashSet<string>(names, StringComparer.Ordinal);
                foreach (var d in d2) combined.Add(d.Identifier.ValueText);
                if (InitializersReferenceAny(group, combined) || InitializersReferenceAny(d2, combined))
                    break;
                group.AddRange(d2);
                foreach (var d in d2) names.Add(d.Identifier.ValueText);
                groupStatements++;
                j++;
            }

            if (groupStatements < 2)
            {
                i++;
                continue;
            }

            var first = (LocalDeclarationStatementSyntax)list[i];
            var merged = new List<VariableDeclaratorSyntax>(group.Count);
            for (int k = 0; k < group.Count; k++)
            {
                var d = group[k];
                if (k > 0) d = d.WithLeadingTrivia(SyntaxFactory.TriviaList(SyntaxFactory.Space));
                if (k < group.Count - 1) d = d.WithTrailingTrivia(default(SyntaxTriviaList));
                merged.Add(d);
            }
            var declaration = SyntaxFactory.VariableDeclaration(
                first.Declaration.Type, SyntaxFactory.SeparatedList(merged));
            list[i] = first.WithDeclaration(declaration);
            list.RemoveRange(i + 1, groupStatements - 1);
            Bump(Verdict.SafeMergeDecl, first);
            changed = true;
            i++;
        }
        return changed;
    }

    private static bool IsMergeableDecl(StatementSyntax stmt, out string typeText,
                                        out List<VariableDeclaratorSyntax> declarators)
    {
        typeText = "";
        declarators = new List<VariableDeclaratorSyntax>();
        if (!(stmt is LocalDeclarationStatementSyntax ld)) return false;
        if (!ld.UsingKeyword.IsKind(SyntaxKind.None)) return false;
        if (ld.Modifiers.Count != 0) return false;
        if (ld.Declaration.Type is RefTypeSyntax) return false;
        typeText = ld.Declaration.Type.WithoutTrivia().ToString();
        if (typeText == "var") return false;
        foreach (var d in ld.Declaration.Variables)
        {
            if (d.ArgumentList != null) return false;
            if (d.Initializer != null)
            {
                var cv = ConstEval.Eval(d.Initializer.Value);
                if (cv.IsKnown && (cv.IsInt || cv.IsBool)) return false;
            }
            declarators.Add(d);
        }
        return declarators.Count > 0;
    }

    private static bool InitializersReferenceAny(List<VariableDeclaratorSyntax> declarators,
                                                 HashSet<string> names)
    {
        foreach (var d in declarators)
        {
            if (d.Initializer == null) continue;
            foreach (var id in d.Initializer.Value.DescendantNodesAndSelf()
                         .OfType<IdentifierNameSyntax>())
                if (names.Contains(id.Identifier.ValueText)) return true;
        }
        return false;
    }

    private bool RemoveDeadCode(List<StatementSyntax> list)
    {
        if (!_deadCode) return false;

        // A declaration in dead code can still be referenced from a preserved
        // targeted label (or a preserved local function) further down the list:
        // `goto L; return; int x; L: x = 5; return x;` compiles, and deleting
        // the declaration would leave `x` undeclared. Preserve any declaration
        // whose name is read by a later statement in this list.
        bool ReferencedLater(int fromIndex, string name)
        {
            for (int k = fromIndex + 1; k < list.Count; k++)
                foreach (var idn in list[k].DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                    if (idn.Identifier.ValueText == name && !IsNamePosition(idn))
                        return true;
            return false;
        }

        bool dead = false;
        int w = 0;
        for (int r = 0; r < list.Count; r++)
        {
            var s = list[r];
            var label = s as LabeledStatementSyntax;
            bool targeted = label != null && _gotoLabels.Contains(label.Identifier.ValueText);
            bool localFunc = s is LocalFunctionStatementSyntax;

            // Unity special dead code: declarations and labels after a terminator are
            // preserved (and processing resumes after them) instead of being deleted.
            bool preserve = _specialDeadCode &&
                            (s is LocalDeclarationStatementSyntax || label != null);
            bool rescueDecl = s is LocalDeclarationStatementSyntax rescueLd &&
                              rescueLd.Declaration.Variables.Any(v => ReferencedLater(r, v.Identifier.ValueText));
            if (dead && !localFunc && !targeted && !preserve && !rescueDecl)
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

    private static bool RemoveEmpties(List<StatementSyntax> list, bool inSection)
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
