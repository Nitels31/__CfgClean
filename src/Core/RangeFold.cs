// CfgClean v3 - value-range branch folding.
//
// Obfuscators often build "sandwiches": a chain of nested guards that re-check a local after
// adding a positive constant, e.g.
//
//     if (v >= 8) { v = v + 9; if (v >= 10) { v = v + 11; ... } }
//
// The inner comparisons are not constant, but they are implied by the enclosing guard and the
// intervening assignments. This pass tracks a simple integer interval per local/parameter and
// folds branches whose condition is decided by that interval.
//
// Note: a range is only shifted by a non-negative constant when the whole
// known range provably cannot wrap past int.MaxValue (see ShiftRange);
// otherwise the bounds are forgotten. This is conservative: a guard that
// only bounds from below does not by itself justify folding after `v += c`.
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal sealed partial class CfgRewriter
{
    private struct Rng
    {
        public long? Min;
        public long? Max;

        public static Rng Any => new Rng { Min = int.MinValue, Max = int.MaxValue };
        public static Rng Of(long v) => new Rng { Min = v, Max = v };
    }

    private sealed class RangeState
    {
        public readonly Dictionary<string, Rng> Ranges = new Dictionary<string, Rng>(StringComparer.Ordinal);

        public RangeState Clone()
        {
            var c = new RangeState();
            foreach (var kv in Ranges) c.Ranges[kv.Key] = kv.Value;
            return c;
        }
    }

    private struct Bound
    {
        public string Name;
        public long? Min;
        public long? Max;

        public Bound(string name, long? min, long? max) { Name = name; Min = min; Max = max; }
    }

    private sealed class CondResult
    {
        public bool? Value;
        public readonly List<Bound> Then = new List<Bound>();
        public readonly List<Bound> Else = new List<Bound>();

        public static CondResult Of(bool v) => new CondResult { Value = v };
    }

    // ------------------------------------------------------------------ entry point
    private bool TryFoldRanges(BlockSyntax body, out BlockSyntax result)
    {
        result = body;
        if (!_rangeFold) return false;
        if (body.ContainsDirectives) return false;
        if (_gotoLabels.Count > 0 && HasTargetedLabel(body)) return false;

        var tracked = CollectRangeVariables(body);
        if (tracked.Count == 0) return false;

        var state = new RangeState();
        foreach (var name in tracked) state.Ranges[name] = Rng.Any;

        bool changed = false;
        var statements = FoldRangeStatements(body.Statements, state, out _, ref changed);
        if (!changed) return false;
        result = body.WithStatements(SyntaxFactory.List(statements));
        return true;
    }

    // ------------------------------------------------------------------ statement walk
    private List<StatementSyntax> FoldRangeStatements(SyntaxList<StatementSyntax> input, RangeState state,
                                                      out bool fallsThrough, ref bool changed)
    {
        var output = new List<StatementSyntax>(input.Count);
        fallsThrough = true;

        foreach (var raw in input)
        {
            _ct.ThrowIfCancellationRequested();
            if (!fallsThrough) { output.Add(raw); continue; }

            switch (raw)
            {
                case IfStatementSyntax iff:
                {
                    var folded = FoldRangeIf(iff, state, ref changed, out bool falls);
                    output.AddRange(folded);
                    fallsThrough = falls;
                    break;
                }
                case BlockSyntax block:
                {
                    var inner = FoldRangeStatements(block.Statements, state, out bool falls, ref changed);
                    output.Add(SameStatements(inner, block.Statements)
                        ? block
                        : block.WithStatements(SyntaxFactory.List(inner)));
                    fallsThrough = falls;
                    break;
                }
                case LocalDeclarationStatementSyntax decl:
                    UpdateDeclarationRange(decl, state);
                    output.Add(decl);
                    break;
                case ExpressionStatementSyntax expr:
                    UpdateExpressionRange(expr, state);
                    if (!TryMergeAddChain(output, expr, state, ref changed))
                        output.Add(expr);
                    break;
                case ReturnStatementSyntax ret:
                    ForgetWrites(ret.Expression, state);
                    output.Add(ret);
                    fallsThrough = false;
                    break;
                case ThrowStatementSyntax thr:
                    ForgetWrites(thr.Expression, state);
                    output.Add(thr);
                    fallsThrough = false;
                    break;
                case BreakStatementSyntax _:
                case ContinueStatementSyntax _:
                case GotoStatementSyntax _:
                    output.Add(raw);
                    fallsThrough = false;
                    break;
                default:
                    // loops, switches, try/lock/using ... may write tracked locals
                    InvalidateWritten(raw, state);
                    output.Add(raw);
                    break;
            }
        }
        return output;
    }

    private StatementSyntax FoldRangeBranch(StatementSyntax branch, RangeState state,
                                            ref bool changed, out bool fallsThrough)
    {
        if (branch is BlockSyntax block)
        {
            var inner = FoldRangeStatements(block.Statements, state, out fallsThrough, ref changed);
            return SameStatements(inner, block.Statements)
                ? block
                : block.WithStatements(SyntaxFactory.List(inner));
        }
        var one = FoldRangeStatements(SyntaxFactory.SingletonList(branch), state, out fallsThrough, ref changed);
        return one.Count == 1 ? one[0] : SyntaxFactory.Block(one);
    }

    private List<StatementSyntax> FoldRangeIf(IfStatementSyntax iff, RangeState state,
                                              ref bool changed, out bool fallsThrough)
    {
        var output = new List<StatementSyntax>();
        fallsThrough = true;

        // Conditions containing assignments are not analysed, but their writes reset ranges.
        if (iff.ContainsDirectives || (_gotoLabels.Count > 0 && HasTargetedLabel(iff)))
        {
            output.Add(iff);
            return output;
        }

        bool writes = HasWrites(iff.Condition);
        if (writes) InvalidateWritten(iff.Condition, state);

        // Only comparisons built from tracked locals and literals are decided. Anything else
        // (a call, a property, a write) may have side effects and must keep its evaluation.
        var cond = (!writes && IsRangeCondition(iff.Condition, state))
            ? EvalRangeCondition(iff.Condition, state)
            : new CondResult();

        // A syntactically constant condition belongs to the const-condition pass;
        // when that is off, leave the branch alone (range-implied folds still apply).
        if (!_constCondition && ConstEval.TryBool(iff.Condition, out _)) cond = new CondResult();

        if (cond.Value.HasValue)
        {
            bool taken = cond.Value.Value;
            ApplyBounds(state, taken ? cond.Then : cond.Else);

            var branch = taken ? iff.Statement : iff.Else?.Statement;
            if (branch != null)
            {
                var folded = FoldRangeBranch(branch, state, ref changed, out fallsThrough);
                EmitBranch(output, folded, iff);
            }
            Bump(Verdict.SafeRangeFold, iff);
            Changed = true;
            changed = true;
            return output;
        }

        var thenState = state.Clone();
        ApplyBounds(thenState, cond.Then);
        var thenBranch = FoldRangeBranch(iff.Statement, thenState, ref changed, out bool thenFalls);

        var elseState = state.Clone();
        ApplyBounds(elseState, cond.Else);
        StatementSyntax? elseBranch = null;
        bool elseFalls = true;
        if (iff.Else != null)
            elseBranch = FoldRangeBranch(iff.Else.Statement, elseState, ref changed, out elseFalls);

        if (thenFalls && elseFalls) MergeRanges(state, thenState, elseState);
        else if (thenFalls) CopyRanges(state, thenState);
        else if (elseFalls) CopyRanges(state, elseState);
        else fallsThrough = false;

        var replaced = iff;
        if (!ReferenceEquals(thenBranch, iff.Statement))
            replaced = replaced.WithStatement(thenBranch);
        if (iff.Else != null && elseBranch != null && !ReferenceEquals(elseBranch, iff.Else.Statement))
            replaced = replaced.WithElse(iff.Else.WithStatement(elseBranch));
        output.Add(replaced);
        return output;
    }

    private static bool SameStatements(List<StatementSyntax> list, SyntaxList<StatementSyntax> original)
    {
        if (list.Count != original.Count) return false;
        for (int i = 0; i < list.Count; i++)
            if (!ReferenceEquals(list[i], original[i])) return false;
        return true;
    }

    // Merge consecutive `x = x + c; x = x + d;` into one statement. Only non-negative deltas
    // are merged: with those, unchecked modular arithmetic is associative and checked overflow
    // still throws in both forms (a positive partial sum cannot exceed the final one).
    // Only tracked int locals/parameters are merged: for float/double the merge changes
    // rounding, and for a property it would change the number of getter/setter calls.
    private bool TryMergeAddChain(List<StatementSyntax> output, ExpressionStatementSyntax current,
                                  RangeState state, ref bool changed)
    {
        if (output.Count == 0) return false;
        if (!(output[output.Count - 1] is ExpressionStatementSyntax previous)) return false;
        if (!TryGetAdd(previous, out string? prevName, out long prevDelta, out bool prevCompound)) return false;
        if (!TryGetAdd(current, out string? name, out long delta, out _)) return false;
        if (name == null || name != prevName) return false;
        if (!state.Ranges.ContainsKey(name)) return false;
        if (prevDelta < 0 || delta < 0) return false;
        if (prevDelta > int.MaxValue - delta) return false;
        if (HasComment(previous) || HasComment(current)) return false;
        if (previous.ContainsDirectives || current.ContainsDirectives) return false;

        long total = prevDelta + delta;
        var literal = SyntaxFactory.ParenthesizedExpression(ConstEval.IntLiteral((int)total));
        ExpressionStatementSyntax merged;

        if (prevCompound)
        {
            merged = SyntaxFactory.ExpressionStatement(
                SyntaxFactory.AssignmentExpression(
                    SyntaxKind.AddAssignmentExpression,
                    SyntaxFactory.IdentifierName(name),
                    literal));
        }
        else
        {
            var add = SyntaxFactory.BinaryExpression(
                SyntaxKind.AddExpression,
                SyntaxFactory.IdentifierName(name),
                literal);
            merged = SyntaxFactory.ExpressionStatement(
                SyntaxFactory.AssignmentExpression(
                    SyntaxKind.SimpleAssignmentExpression,
                    SyntaxFactory.IdentifierName(name),
                    add));
        }

        output[output.Count - 1] = merged
            .WithLeadingTrivia(previous.GetLeadingTrivia())
            .WithTrailingTrivia(previous.GetTrailingTrivia());

        Bump(Verdict.SafeAddChain, current);
        Changed = true;
        changed = true;
        return true;
    }

    private static bool TryGetAdd(ExpressionStatementSyntax stmt, out string? name, out long delta, out bool compound)
    {
        name = null;
        delta = 0;
        compound = false;

        if (!(stmt.Expression is AssignmentExpressionSyntax assign)) return false;
        if (!(assign.Left is IdentifierNameSyntax id)) return false;

        if (assign.IsKind(SyntaxKind.AddAssignmentExpression))
        {
            if (!ConstEval.TryInt(assign.Right, out delta) || delta < 0) return false;
            name = id.Identifier.ValueText;
            compound = true;
            return true;
        }

        if (!assign.IsKind(SyntaxKind.SimpleAssignmentExpression)) return false;
        if (!TryNamePlusConst(assign.Right, id.Identifier.ValueText, out delta) || delta < 0) return false;
        name = id.Identifier.ValueText;
        return true;
    }

    private static bool HasComment(SyntaxNode node)
    {
        foreach (var trivia in node.GetLeadingTrivia())
            if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) ||
                trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) ||
                trivia.IsDirective)
                return true;
        foreach (var trivia in node.GetTrailingTrivia())
            if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) ||
                trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) ||
                trivia.IsDirective)
                return true;
        return false;
    }

    // ------------------------------------------------------------------ condition evaluation
    // A condition this pass is allowed to reason about: literals, tracked locals, `!`, `&&`, `||`
    // and a comparison between a tracked local and a compile-time integer. No calls, no members,
    // no property getters, no assignments.
    private static bool IsRangeCondition(ExpressionSyntax expression, RangeState state)
    {
        var e = ConstEval.Unparen(expression);
        switch (e)
        {
            case LiteralExpressionSyntax lit:
                return lit.IsKind(SyntaxKind.TrueLiteralExpression) ||
                       lit.IsKind(SyntaxKind.FalseLiteralExpression) ||
                       ConstEval.TryInt(lit, out _);

            case IdentifierNameSyntax id:
                return state.Ranges.ContainsKey(id.Identifier.ValueText);

            case PrefixUnaryExpressionSyntax not when not.IsKind(SyntaxKind.LogicalNotExpression):
                return IsRangeCondition(not.Operand, state);

            case BinaryExpressionSyntax bin when
                bin.IsKind(SyntaxKind.LogicalAndExpression) || bin.IsKind(SyntaxKind.LogicalOrExpression):
                return IsRangeCondition(bin.Left, state) && IsRangeCondition(bin.Right, state);

            case BinaryExpressionSyntax bin when IsRelational(bin.Kind()):
            {
                var left = ConstEval.Unparen(bin.Left);
                var right = ConstEval.Unparen(bin.Right);
                bool leftVar = left is IdentifierNameSyntax lid &&
                               state.Ranges.ContainsKey(lid.Identifier.ValueText);
                bool rightVar = right is IdentifierNameSyntax rid &&
                                state.Ranges.ContainsKey(rid.Identifier.ValueText);
                if (leftVar && ConstEval.TryInt(right, out _)) return true;
                if (rightVar && ConstEval.TryInt(left, out _)) return true;
                return false;
            }
        }
        return false;
    }

    private static CondResult EvalRangeCondition(ExpressionSyntax expression, RangeState state)
    {
        var e = ConstEval.Unparen(expression);

        if (e.IsKind(SyntaxKind.TrueLiteralExpression)) return CondResult.Of(true);
        if (e.IsKind(SyntaxKind.FalseLiteralExpression)) return CondResult.Of(false);

        if (e is PrefixUnaryExpressionSyntax not && not.IsKind(SyntaxKind.LogicalNotExpression))
        {
            var inner = EvalRangeCondition(not.Operand, state);
            var res = new CondResult();
            if (inner.Value.HasValue) res.Value = !inner.Value.Value;
            res.Then.AddRange(inner.Else);
            res.Else.AddRange(inner.Then);
            return res;
        }

        if (e is BinaryExpressionSyntax bin)
        {
            if (bin.IsKind(SyntaxKind.LogicalAndExpression))
            {
                var left = EvalRangeCondition(bin.Left, state);
                if (left.Value == false) return CondResult.Of(false);

                var rightState = state.Clone();
                ApplyBounds(rightState, left.Then);
                var right = EvalRangeCondition(bin.Right, rightState);

                var res = new CondResult();
                if (left.Value == true)
                {
                    res.Value = right.Value;
                    res.Then.AddRange(left.Then);
                    res.Then.AddRange(right.Then);
                    res.Else.AddRange(left.Then);
                    res.Else.AddRange(right.Else);
                }
                else if (right.Value == true)
                {
                    // A && true == A
                    res.Value = left.Value;
                    res.Then.AddRange(left.Then);
                    res.Else.AddRange(left.Else);
                }
                else if (right.Value == false)
                {
                    res.Value = false;
                }
                else
                {
                    res.Then.AddRange(left.Then);
                    res.Then.AddRange(right.Then);
                }
                return res;
            }

            if (bin.IsKind(SyntaxKind.LogicalOrExpression))
            {
                var left = EvalRangeCondition(bin.Left, state);
                if (left.Value == true) return CondResult.Of(true);

                var rightState = state.Clone();
                ApplyBounds(rightState, left.Else);
                var right = EvalRangeCondition(bin.Right, rightState);

                var res = new CondResult();
                if (left.Value == false)
                {
                    res.Value = right.Value;
                    res.Then.AddRange(left.Else);
                    res.Then.AddRange(right.Then);
                    res.Else.AddRange(left.Else);
                    res.Else.AddRange(right.Else);
                }
                else if (right.Value == false)
                {
                    // A || false == A
                    res.Value = left.Value;
                    res.Then.AddRange(left.Then);
                    res.Else.AddRange(left.Else);
                }
                else if (right.Value == true)
                {
                    res.Value = true;
                }
                else
                {
                    res.Else.AddRange(left.Else);
                    res.Else.AddRange(right.Else);
                }
                return res;
            }

            return EvalRangeComparison(bin, state);
        }

        return new CondResult();
    }

    private static CondResult EvalRangeComparison(BinaryExpressionSyntax bin, RangeState state)
    {
        SyntaxKind kind = bin.Kind();
        if (!IsRelational(kind)) return new CondResult();

        var left = ConstEval.Unparen(bin.Left);
        var right = ConstEval.Unparen(bin.Right);

        if (!TryTrackedName(left, state, out string? name))
        {
            if (!TryTrackedName(right, state, out name)) return new CondResult();
            // swap sides: c < x  ->  x > c
            var tmp = left;
            left = right;
            right = tmp;
            kind = FlipRelational(kind);
        }

        if (!ConstEval.TryInt(right, out long c)) return new CondResult();

        var r = state.Ranges[name!];
        var res = new CondResult();

        switch (kind)
        {
            case SyntaxKind.GreaterThanOrEqualExpression:
                if (r.Min.HasValue && r.Min.Value >= c) res.Value = true;
                else if (r.Max.HasValue && r.Max.Value < c) res.Value = false;
                res.Then.Add(new Bound(name!, c, null));
                if (c != long.MinValue) res.Else.Add(new Bound(name!, null, c - 1));
                break;

            case SyntaxKind.GreaterThanExpression:
                if (r.Min.HasValue && r.Min.Value > c) res.Value = true;
                else if (r.Max.HasValue && r.Max.Value <= c) res.Value = false;
                if (c != long.MaxValue) res.Then.Add(new Bound(name!, c + 1, null));
                res.Else.Add(new Bound(name!, null, c));
                break;

            case SyntaxKind.LessThanOrEqualExpression:
                if (r.Max.HasValue && r.Max.Value <= c) res.Value = true;
                else if (r.Min.HasValue && r.Min.Value > c) res.Value = false;
                res.Then.Add(new Bound(name!, null, c));
                if (c != long.MaxValue) res.Else.Add(new Bound(name!, c + 1, null));
                break;

            case SyntaxKind.LessThanExpression:
                if (r.Max.HasValue && r.Max.Value < c) res.Value = true;
                else if (r.Min.HasValue && r.Min.Value >= c) res.Value = false;
                if (c != long.MinValue) res.Then.Add(new Bound(name!, null, c - 1));
                res.Else.Add(new Bound(name!, c, null));
                break;

            case SyntaxKind.EqualsExpression:
                if (r.Min.HasValue && r.Max.HasValue && r.Min.Value == c && r.Max.Value == c)
                    res.Value = true;
                else if ((r.Min.HasValue && r.Min.Value > c) || (r.Max.HasValue && r.Max.Value < c))
                    res.Value = false;
                res.Then.Add(new Bound(name!, c, c));
                break;

            case SyntaxKind.NotEqualsExpression:
                if ((r.Min.HasValue && r.Min.Value > c) || (r.Max.HasValue && r.Max.Value < c))
                    res.Value = true;
                else if (r.Min.HasValue && r.Max.HasValue && r.Min.Value == c && r.Max.Value == c)
                    res.Value = false;
                if (r.Min.HasValue && r.Min.Value == c && c != long.MaxValue)
                    res.Then.Add(new Bound(name!, c + 1, null));
                else if (r.Max.HasValue && r.Max.Value == c && c != long.MinValue)
                    res.Then.Add(new Bound(name!, null, c - 1));
                res.Else.Add(new Bound(name!, c, c));
                break;
        }
        return res;
    }

    private static bool IsRelational(SyntaxKind k)
    {
        switch (k)
        {
            case SyntaxKind.GreaterThanOrEqualExpression:
            case SyntaxKind.GreaterThanExpression:
            case SyntaxKind.LessThanOrEqualExpression:
            case SyntaxKind.LessThanExpression:
            case SyntaxKind.EqualsExpression:
            case SyntaxKind.NotEqualsExpression:
                return true;
        }
        return false;
    }

    private static SyntaxKind FlipRelational(SyntaxKind k)
    {
        switch (k)
        {
            case SyntaxKind.GreaterThanOrEqualExpression: return SyntaxKind.LessThanOrEqualExpression;
            case SyntaxKind.GreaterThanExpression: return SyntaxKind.LessThanExpression;
            case SyntaxKind.LessThanOrEqualExpression: return SyntaxKind.GreaterThanOrEqualExpression;
            case SyntaxKind.LessThanExpression: return SyntaxKind.GreaterThanExpression;
            default: return k;
        }
    }

    private static bool TryTrackedName(ExpressionSyntax e, RangeState state, out string? name)
    {
        name = null;
        if (!(e is IdentifierNameSyntax id)) return false;
        if (!state.Ranges.ContainsKey(id.Identifier.ValueText)) return false;
        name = id.Identifier.ValueText;
        return true;
    }

    // ------------------------------------------------------------------ range updates
    private static void UpdateDeclarationRange(LocalDeclarationStatementSyntax decl, RangeState state)
    {
        foreach (var v in decl.Declaration.Variables)
        {
            string name = v.Identifier.ValueText;
            if (!state.Ranges.ContainsKey(name)) continue;

            if (v.Initializer == null)
            {
                state.Ranges[name] = Rng.Any;
                continue;
            }

            if (HasWrites(v.Initializer.Value))
            {
                InvalidateWritten(v.Initializer.Value, state);
                state.Ranges[name] = Rng.Any;
                continue;
            }

            state.Ranges[name] = ConstEval.TryInt(v.Initializer.Value, out long c)
                ? Rng.Of(c)
                : Rng.Any;
        }
    }

    private static void UpdateExpressionRange(ExpressionStatementSyntax stmt, RangeState state)
    {
        var writes = WrittenNames(stmt.Expression);
        if (writes.Count == 0) return;

        if (writes.Count == 1 &&
            stmt.Expression is AssignmentExpressionSyntax assign &&
            assign.Left is IdentifierNameSyntax target &&
            state.Ranges.ContainsKey(target.Identifier.ValueText))
        {
            ApplyRangeAssignment(assign, target.Identifier.ValueText, state);
            return;
        }

        if (writes.Count == 1 &&
            (stmt.Expression is PrefixUnaryExpressionSyntax pre || stmt.Expression is PostfixUnaryExpressionSyntax) &&
            TryIncDecName(stmt.Expression, out string? incName) && incName != null &&
            state.Ranges.ContainsKey(incName))
        {
            // i++ / ++i can be treated as +1; decrements lose the lower bound.
            if (stmt.Expression.Kind() == SyntaxKind.PostIncrementExpression ||
                stmt.Expression.Kind() == SyntaxKind.PreIncrementExpression)
                ShiftRange(state, incName, 1);
            else
                state.Ranges[incName] = Rng.Any;
            return;
        }

        foreach (var name in writes)
            if (state.Ranges.ContainsKey(name)) state.Ranges[name] = Rng.Any;
    }

    private static bool TryIncDecName(ExpressionSyntax e, out string? name)
    {
        name = null;
        ExpressionSyntax? operand = null;
        if (e is PrefixUnaryExpressionSyntax pre) operand = pre.Operand;
        else if (e is PostfixUnaryExpressionSyntax post) operand = post.Operand;
        if (operand is IdentifierNameSyntax id)
        {
            name = id.Identifier.ValueText;
            return true;
        }
        return false;
    }

    private static void ApplyRangeAssignment(AssignmentExpressionSyntax assign, string name, RangeState state)
    {
        if (assign.IsKind(SyntaxKind.SimpleAssignmentExpression))
        {
            if (ConstEval.TryInt(assign.Right, out long c))
            {
                state.Ranges[name] = Rng.Of(c);
            }
            else if (TryNamePlusConst(assign.Right, name, out long delta))
            {
                ShiftRange(state, name, delta);
            }
            else if (ConstEval.Unparen(assign.Right) is IdentifierNameSyntax same &&
                     same.Identifier.ValueText == name)
            {
                // x = x; keep the range
            }
            else
            {
                state.Ranges[name] = Rng.Any;
            }
            return;
        }

        if (assign.IsKind(SyntaxKind.AddAssignmentExpression) &&
            ConstEval.TryInt(assign.Right, out long add))
        {
            ShiftRange(state, name, add);
            return;
        }

        state.Ranges[name] = Rng.Any;
    }

    private static bool TryNamePlusConst(ExpressionSyntax e, string name, out long delta)
    {
        delta = 0;
        e = ConstEval.Unparen(e);
        if (!(e is BinaryExpressionSyntax bin) || !bin.IsKind(SyntaxKind.AddExpression)) return false;

        var left = ConstEval.Unparen(bin.Left);
        var right = ConstEval.Unparen(bin.Right);

        if (left is IdentifierNameSyntax lid && lid.Identifier.ValueText == name &&
            ConstEval.TryInt(right, out delta))
            return true;

        if (right is IdentifierNameSyntax rid && rid.Identifier.ValueText == name &&
            ConstEval.TryInt(left, out delta))
            return true;

        return false;
    }

    private static void ShiftRange(RangeState state, string name, long delta)
    {
        // Bounds are only propagated for non-negative increments; subtraction/modular wrap
        // would invalidate the reasoning.
        if (delta < 0)
        {
            state.Ranges[name] = Rng.Any;
            return;
        }

        var r = state.Ranges[name];

        // Soundness: adding delta wraps every value above int.MaxValue - delta
        // to a negative result, which would fall *below* the shifted lower
        // bound. The shifted bounds are therefore only valid when the whole
        // known range provably cannot wrap; otherwise forget both bounds.
        // (With the initial Any range - Max == int.MaxValue - a positive shift
        // always forgets, so a fold after `v += c` needs an upper guard too.)
        if (!r.Max.HasValue || r.Max.Value > int.MaxValue - delta)
        {
            state.Ranges[name] = new Rng { Min = null, Max = null };
            return;
        }

        long? min = r.Min.HasValue ? r.Min.Value + delta : null;
        long? max = r.Max.Value + delta;

        if (min.HasValue && (min.Value < int.MinValue || min.Value > int.MaxValue)) min = null;
        if (min.HasValue && max.HasValue && min.Value > max.Value) { min = null; max = null; }

        state.Ranges[name] = new Rng { Min = min, Max = max };
    }

    private static void ApplyBounds(RangeState state, List<Bound> bounds)
    {
        foreach (var b in bounds)
        {
            if (!state.Ranges.TryGetValue(b.Name, out var r)) continue;

            if (b.Min.HasValue) r.Min = r.Min.HasValue ? Math.Max(r.Min.Value, b.Min.Value) : b.Min;
            if (b.Max.HasValue) r.Max = r.Max.HasValue ? Math.Min(r.Max.Value, b.Max.Value) : b.Max;

            if (r.Min.HasValue && r.Min.Value < int.MinValue) r.Min = int.MinValue;
            if (r.Max.HasValue && r.Max.Value > int.MaxValue) r.Max = int.MaxValue;
            if (r.Min.HasValue && r.Min.Value > int.MaxValue) r.Min = long.MaxValue;
            if (r.Max.HasValue && r.Max.Value < int.MinValue) r.Max = long.MinValue;

            if (r.Min.HasValue && r.Max.HasValue && r.Min.Value > r.Max.Value)
            {
                r.Min = null;
                r.Max = null;
            }
            state.Ranges[b.Name] = r;
        }
    }

    private static void MergeRanges(RangeState target, RangeState a, RangeState b)
    {
        foreach (var key in target.Ranges.Keys.ToList())
        {
            var ra = a.Ranges[key];
            var rb = b.Ranges[key];
            long? min = ra.Min.HasValue && rb.Min.HasValue
                ? Math.Min(ra.Min.Value, rb.Min.Value)
                : (long?)null;
            long? max = ra.Max.HasValue && rb.Max.HasValue
                ? Math.Max(ra.Max.Value, rb.Max.Value)
                : (long?)null;
            target.Ranges[key] = new Rng { Min = min, Max = max };
        }
    }

    private static void CopyRanges(RangeState target, RangeState source)
    {
        foreach (var key in target.Ranges.Keys.ToList())
            target.Ranges[key] = source.Ranges[key];
    }

    // ------------------------------------------------------------------ write tracking
    private static bool HasWrites(SyntaxNode node) => WrittenNames(node).Count > 0;

    private static HashSet<string> WrittenNames(SyntaxNode node)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in node.DescendantNodesAndSelf())
        {
            switch (n)
            {
                case AssignmentExpressionSyntax a:
                    // Covers plain assignments and tuple deconstruction: (x, y) = ... .
                    // Missing the latter kept a stale range for x and folded the next guard.
                    CollectAssignmentTargets(a.Left, names);
                    break;
                case PrefixUnaryExpressionSyntax pre when
                    pre.IsKind(SyntaxKind.PreIncrementExpression) ||
                    pre.IsKind(SyntaxKind.PreDecrementExpression) ||
                    pre.IsKind(SyntaxKind.AddressOfExpression):
                    if (pre.Operand is IdentifierNameSyntax pid) names.Add(pid.Identifier.ValueText);
                    break;
                case PostfixUnaryExpressionSyntax post when
                    post.IsKind(SyntaxKind.PostIncrementExpression) ||
                    post.IsKind(SyntaxKind.PostDecrementExpression):
                    if (post.Operand is IdentifierNameSyntax poid) names.Add(poid.Identifier.ValueText);
                    break;
                case ArgumentSyntax arg when !arg.RefKindKeyword.IsKind(SyntaxKind.None):
                    if (arg.Expression is IdentifierNameSyntax aid) names.Add(aid.Identifier.ValueText);
                    break;
                case RefExpressionSyntax re when re.Expression is IdentifierNameSyntax rid:
                    names.Add(rid.Identifier.ValueText);
                    break;
            }
        }
        return names;
    }

    private static void CollectAssignmentTargets(ExpressionSyntax target, HashSet<string> names)
    {
        target = ConstEval.Unparen(target);
        switch (target)
        {
            case IdentifierNameSyntax id:
                names.Add(id.Identifier.ValueText);
                break;
            case TupleExpressionSyntax tuple:
                foreach (var argument in tuple.Arguments)
                    CollectAssignmentTargets(argument.Expression, names);
                break;
            case DeclarationExpressionSyntax declaration:
                CollectDesignation(declaration.Designation, names);
                break;
        }
    }

    private static void CollectDesignation(VariableDesignationSyntax? designation, HashSet<string> names)
    {
        switch (designation)
        {
            case SingleVariableDesignationSyntax single:
                names.Add(single.Identifier.ValueText);
                break;
            case ParenthesizedVariableDesignationSyntax parenthesized:
                foreach (var variable in parenthesized.Variables)
                    CollectDesignation(variable, names);
                break;
        }
    }

    private static void ForgetWrites(SyntaxNode? node, RangeState state)
    {
        if (node != null) InvalidateWritten(node, state);
    }

    private static void InvalidateWritten(SyntaxNode node, RangeState state)
    {
        foreach (var name in WrittenNames(node))
            if (state.Ranges.ContainsKey(name)) state.Ranges[name] = Rng.Any;
    }

    // ------------------------------------------------------------------ variable collection
    private static HashSet<string> CollectRangeVariables(BlockSyntax body)
    {
        var tracked = new HashSet<string>(StringComparer.Ordinal);
        if (body.Parent is AnonymousFunctionExpressionSyntax) return tracked;

        var parameters = OwnerParameters(body.Parent);
        var ownerParams = new List<string>();
        if (parameters != null)
            foreach (var p in parameters.Parameters)
                if (IsIntType(p.Type) && IsPlainParameter(p))
                    ownerParams.Add(p.Identifier.ValueText);

        var locals = new List<string>();
        foreach (var decl in body.DescendantNodesAndSelf().OfType<LocalDeclarationStatementSyntax>())
        {
            if (!IsIntType(decl.Declaration.Type)) continue;
            if (decl.Modifiers.Any(SyntaxKind.ConstKeyword)) continue;
            if (IsInsideNestedFunction(decl, body)) continue;
            foreach (var v in decl.Declaration.Variables)
                locals.Add(v.Identifier.ValueText);
        }

        if (ownerParams.Count == 0 && locals.Count == 0) return tracked;

        var counts = DeclarationCounts(body, ownerParams);
        var members = TypeMemberNames(body.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault());

        foreach (var name in ownerParams.Concat(locals).Distinct(StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(name)) continue;
            if (!counts.TryGetValue(name, out int count) || count != 1) continue;
            if (members.Contains(name)) continue;
            if (IsCaptured(body, name)) continue;
            if (IsByRefUsed(body, name)) continue;
            tracked.Add(name);
        }
        return tracked;
    }

    private static ParameterListSyntax? OwnerParameters(SyntaxNode? owner)
    {
        switch (owner)
        {
            case BaseMethodDeclarationSyntax method: return method.ParameterList;
            case LocalFunctionStatementSyntax local: return local.ParameterList;
            default: return null;
        }
    }

    private static Dictionary<string, int> DeclarationCounts(BlockSyntax body, List<string> ownerParams)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        void Count(string? name)
        {
            if (string.IsNullOrEmpty(name)) return;
            counts.TryGetValue(name, out int c);
            counts[name] = c + 1;
        }

        foreach (var name in ownerParams) Count(name);
        foreach (var n in body.DescendantNodesAndSelf())
        {
            switch (n)
            {
                case ParameterSyntax p: Count(p.Identifier.ValueText); break;
                case VariableDeclaratorSyntax v: Count(v.Identifier.ValueText); break;
                case SingleVariableDesignationSyntax sv: Count(sv.Identifier.ValueText); break;
                case ForEachStatementSyntax fe: Count(fe.Identifier.ValueText); break;
                case CatchDeclarationSyntax cd: Count(cd.Identifier.ValueText); break;
                case LocalFunctionStatementSyntax lf: Count(lf.Identifier.ValueText); break;
            }
        }
        return counts;
    }

    private static HashSet<string> TypeMemberNames(TypeDeclarationSyntax? type)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (type == null) return names;
        foreach (var member in type.Members)
        {
            switch (member)
            {
                case MethodDeclarationSyntax m: names.Add(m.Identifier.ValueText); break;
                case PropertyDeclarationSyntax p: names.Add(p.Identifier.ValueText); break;
                case EventDeclarationSyntax e: names.Add(e.Identifier.ValueText); break;
                case BaseFieldDeclarationSyntax f:
                    foreach (var v in f.Declaration.Variables) names.Add(v.Identifier.ValueText);
                    break;
                case TypeDeclarationSyntax t: names.Add(t.Identifier.ValueText); break;
                case DelegateDeclarationSyntax d: names.Add(d.Identifier.ValueText); break;
            }
        }
        return names;
    }

    private static bool IsCaptured(BlockSyntax body, string name)
    {
        foreach (var fn in body.DescendantNodes().Where(n =>
                     n is AnonymousFunctionExpressionSyntax || n is LocalFunctionStatementSyntax))
            foreach (var id in fn.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                if (id.Identifier.ValueText == name) return true;
        return false;
    }

    private static bool IsByRefUsed(BlockSyntax body, string name)
    {
        foreach (var n in body.DescendantNodesAndSelf())
        {
            if (n is ArgumentSyntax arg && !arg.RefKindKeyword.IsKind(SyntaxKind.None) &&
                arg.Expression is IdentifierNameSyntax aid && aid.Identifier.ValueText == name)
                return true;
            if (n is RefExpressionSyntax re && re.Expression is IdentifierNameSyntax rid &&
                rid.Identifier.ValueText == name)
                return true;
            if (n is PrefixUnaryExpressionSyntax pre && pre.IsKind(SyntaxKind.AddressOfExpression) &&
                pre.Operand is IdentifierNameSyntax pid && pid.Identifier.ValueText == name)
                return true;
        }
        return false;
    }

    private static bool IsInsideNestedFunction(SyntaxNode node, BlockSyntax body)
    {
        for (var p = node.Parent; p != null && p != body; p = p.Parent)
            if (p is AnonymousFunctionExpressionSyntax || p is LocalFunctionStatementSyntax)
                return true;
        return false;
    }

    private static bool IsPlainParameter(ParameterSyntax p)
        => !p.Modifiers.Any(SyntaxKind.RefKeyword) && !p.Modifiers.Any(SyntaxKind.OutKeyword) &&
           !p.Modifiers.Any(SyntaxKind.InKeyword) && !p.Modifiers.Any(SyntaxKind.ParamsKeyword);

    private static bool IsIntType(TypeSyntax? type)
        => type is PredefinedTypeSyntax pt && pt.Keyword.IsKind(SyntaxKind.IntKeyword);
}
