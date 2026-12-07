// Constant-expression evaluator used by every transform.
// Pure and conservative: only literals / unary / casts / integer binary operators.
// Any doubt (division by zero, overflow, unknown type, non-int32 shift) -> Unknown.
using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal enum ConstKind { Unknown, Int, Bool }

internal readonly struct ConstValue
{
    public readonly ConstKind Kind;
    public readonly long Int;
    public readonly bool Bool;
    public readonly bool Int32; // natural type is int (or smaller)

    private ConstValue(ConstKind kind, long i, bool b, bool int32)
    { Kind = kind; Int = i; Bool = b; Int32 = int32; }

    public static readonly ConstValue Unknown = default;
    public static ConstValue FromInt(long v, bool int32) => new ConstValue(ConstKind.Int, v, false, int32);
    public static ConstValue FromBool(bool v) => new ConstValue(ConstKind.Bool, 0, v, false);

    public bool IsKnown => Kind != ConstKind.Unknown;
    public bool IsInt => Kind == ConstKind.Int;
    public bool IsBool => Kind == ConstKind.Bool;
}

internal static class ConstEval
{
    public static ExpressionSyntax Unparen(ExpressionSyntax e)
    {
        while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
        return e;
    }

    public static bool TryInt(ExpressionSyntax? e, out long v)
    {
        var c = Eval(e);
        if (c.IsInt) { v = c.Int; return true; }
        v = 0; return false;
    }

    public static bool TryBool(ExpressionSyntax? e, out bool v)
    {
        var c = Eval(e);
        if (c.IsBool) { v = c.Bool; return true; }
        v = false; return false;
    }

    public static ConstValue Eval(ExpressionSyntax? e)
    {
        if (e == null) return ConstValue.Unknown;
        e = Unparen(e);

        switch (e)
        {
            case LiteralExpressionSyntax lit:
                if (lit.IsKind(SyntaxKind.NumericLiteralExpression))
                {
                    object? o = lit.Token.Value;
                    if (o is int i) return ConstValue.FromInt(i, true);
                    if (o is uint ui) return ConstValue.FromInt(ui, false);
                    if (o is long l) return ConstValue.FromInt(l, false);
                    if (o is ulong ul && ul <= long.MaxValue) return ConstValue.FromInt((long)ul, false);
                    return ConstValue.Unknown;
                }
                if (lit.IsKind(SyntaxKind.TrueLiteralExpression)) return ConstValue.FromBool(true);
                if (lit.IsKind(SyntaxKind.FalseLiteralExpression)) return ConstValue.FromBool(false);
                if (lit.IsKind(SyntaxKind.CharacterLiteralExpression) && lit.Token.Value is char ch)
                    return ConstValue.FromInt(ch, true);
                return ConstValue.Unknown;

            case PrefixUnaryExpressionSyntax pu:
                {
                    var a = Eval(pu.Operand);
                    if (!a.IsKnown) return ConstValue.Unknown;
                    if (pu.IsKind(SyntaxKind.LogicalNotExpression))
                        return a.IsBool ? ConstValue.FromBool(!a.Bool) : ConstValue.Unknown;
                    if (!a.IsInt) return ConstValue.Unknown;
                    try
                    {
                        if (pu.IsKind(SyntaxKind.UnaryMinusExpression)) return ConstValue.FromInt(checked(-a.Int), a.Int32);
                        if (pu.IsKind(SyntaxKind.UnaryPlusExpression)) return a;
                        if (pu.IsKind(SyntaxKind.BitwiseNotExpression)) return ConstValue.FromInt(~a.Int, a.Int32);
                    }
                    catch (OverflowException) { return ConstValue.Unknown; }
                    return ConstValue.Unknown;
                }

            case CastExpressionSyntax c:
                {
                    var a = Eval(c.Expression);
                    if (!a.IsInt || !(c.Type is PredefinedTypeSyntax pt)) return ConstValue.Unknown;
                    try
                    {
                        switch (pt.Keyword.Kind())
                        {
                            case SyntaxKind.IntKeyword: return ConstValue.FromInt(checked((int)a.Int), true);
                            case SyntaxKind.LongKeyword: return ConstValue.FromInt(a.Int, false);
                            case SyntaxKind.ShortKeyword: return ConstValue.FromInt(checked((short)a.Int), true);
                            case SyntaxKind.SByteKeyword: return ConstValue.FromInt(checked((sbyte)a.Int), true);
                            case SyntaxKind.ByteKeyword: return ConstValue.FromInt(checked((byte)a.Int), true);
                            case SyntaxKind.UShortKeyword: return ConstValue.FromInt(checked((ushort)a.Int), true);
                            case SyntaxKind.UIntKeyword: return ConstValue.FromInt(checked((uint)a.Int), false);
                            case SyntaxKind.CharKeyword: return ConstValue.FromInt(checked((char)a.Int), true);
                            case SyntaxKind.ULongKeyword:
                                if (a.Int < 0) return ConstValue.Unknown;
                                return ConstValue.FromInt(a.Int, false);
                        }
                    }
                    catch (OverflowException) { return ConstValue.Unknown; }
                    return ConstValue.Unknown;
                }

            case BinaryExpressionSyntax be:
                return EvalBinary(be);
        }
        return ConstValue.Unknown;
    }

    private static ConstValue EvalBinary(BinaryExpressionSyntax be)
    {
        var k = be.Kind();

        if (k == SyntaxKind.LogicalAndExpression)
        {
            var l = Eval(be.Left);
            if (l.IsBool && !l.Bool) return ConstValue.FromBool(false);
            var r = Eval(be.Right);
            if (l.IsBool && r.IsBool) return ConstValue.FromBool(l.Bool && r.Bool);
            return ConstValue.Unknown;
        }
        if (k == SyntaxKind.LogicalOrExpression)
        {
            var l = Eval(be.Left);
            if (l.IsBool && l.Bool) return ConstValue.FromBool(true);
            var r = Eval(be.Right);
            if (l.IsBool && r.IsBool) return ConstValue.FromBool(l.Bool || r.Bool);
            return ConstValue.Unknown;
        }

        var lv = Eval(be.Left);
        var rv = Eval(be.Right);

        if (k == SyntaxKind.EqualsExpression || k == SyntaxKind.NotEqualsExpression)
        {
            if (lv.IsBool && rv.IsBool)
                return ConstValue.FromBool(k == SyntaxKind.EqualsExpression ? lv.Bool == rv.Bool : lv.Bool != rv.Bool);
        }

        if (!lv.IsInt || !rv.IsInt) return ConstValue.Unknown;
        long a = lv.Int, b = rv.Int;
        bool i32 = lv.Int32 && rv.Int32;

        try
        {
            switch (k)
            {
                case SyntaxKind.AddExpression: return ConstValue.FromInt(checked(a + b), i32);
                case SyntaxKind.SubtractExpression: return ConstValue.FromInt(checked(a - b), i32);
                case SyntaxKind.MultiplyExpression: return ConstValue.FromInt(checked(a * b), i32);
                case SyntaxKind.DivideExpression:
                    if (b == 0) return ConstValue.Unknown;
                    return ConstValue.FromInt(checked(a / b), i32);
                case SyntaxKind.ModuloExpression:
                    if (b == 0) return ConstValue.Unknown;
                    return ConstValue.FromInt(checked(a % b), i32);
                case SyntaxKind.LeftShiftExpression:
                case SyntaxKind.RightShiftExpression:
                case SyntaxKind.UnsignedRightShiftExpression:
                    {
                        if (!i32 || b < 0 || b > 31) return ConstValue.Unknown;
                        int ai = (int)a, sh = (int)b;
                        int res = k == SyntaxKind.LeftShiftExpression
                            ? unchecked(ai << sh)
                            : (k == SyntaxKind.RightShiftExpression ? ai >> sh : (int)((uint)ai >> sh));
                        return ConstValue.FromInt(res, true);
                    }
                case SyntaxKind.BitwiseAndExpression: return ConstValue.FromInt(a & b, i32);
                case SyntaxKind.BitwiseOrExpression: return ConstValue.FromInt(a | b, i32);
                case SyntaxKind.ExclusiveOrExpression: return ConstValue.FromInt(a ^ b, i32);
                case SyntaxKind.LessThanExpression: return ConstValue.FromBool(a < b);
                case SyntaxKind.GreaterThanExpression: return ConstValue.FromBool(a > b);
                case SyntaxKind.LessThanOrEqualExpression: return ConstValue.FromBool(a <= b);
                case SyntaxKind.GreaterThanOrEqualExpression: return ConstValue.FromBool(a >= b);
                case SyntaxKind.EqualsExpression: return ConstValue.FromBool(a == b);
                case SyntaxKind.NotEqualsExpression: return ConstValue.FromBool(a != b);
            }
        }
        catch (OverflowException) { return ConstValue.Unknown; }
        return ConstValue.Unknown;
    }

    // Int32-only fold used for the "constant literal arithmetic" transform.
    public static bool TryFoldInt32(ExpressionSyntax? e, out int value)
    {
        value = 0;
        if (e == null) return false;
        e = Unparen(e);

        switch (e)
        {
            case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.NumericLiteralExpression):
                if (lit.Token.Value is int i) { value = i; return true; }
                return false;

            case PrefixUnaryExpressionSyntax pu:
                {
                    if (!TryFoldInt32(pu.Operand, out int a)) return false;
                    try
                    {
                        if (pu.IsKind(SyntaxKind.UnaryMinusExpression)) { value = checked(-a); return true; }
                        if (pu.IsKind(SyntaxKind.UnaryPlusExpression)) { value = a; return true; }
                        if (pu.IsKind(SyntaxKind.BitwiseNotExpression)) { value = ~a; return true; }
                    }
                    catch (OverflowException) { return false; }
                    return false;
                }

            case CastExpressionSyntax c when c.Type is PredefinedTypeSyntax pt:
                {
                    if (!TryFoldInt32(c.Expression, out int a)) return false;
                    try
                    {
                        switch (pt.Keyword.Kind())
                        {
                            case SyntaxKind.IntKeyword: value = a; return true;
                            case SyntaxKind.ShortKeyword: value = checked((short)a); return true;
                            case SyntaxKind.SByteKeyword: value = checked((sbyte)a); return true;
                            case SyntaxKind.ByteKeyword: value = checked((byte)a); return true;
                            case SyntaxKind.UShortKeyword: value = checked((ushort)a); return true;
                        }
                    }
                    catch (OverflowException) { return false; }
                    return false;
                }

            case BinaryExpressionSyntax be:
                {
                    if (!TryFoldInt32(be.Left, out int a) || !TryFoldInt32(be.Right, out int b)) return false;
                    try
                    {
                        switch (be.Kind())
                        {
                            case SyntaxKind.AddExpression: value = checked(a + b); return true;
                            case SyntaxKind.SubtractExpression: value = checked(a - b); return true;
                            case SyntaxKind.MultiplyExpression: value = checked(a * b); return true;
                            case SyntaxKind.DivideExpression:
                                if (b == 0) return false;
                                value = a / b; return true;
                            case SyntaxKind.ModuloExpression:
                                if (b == 0) return false;
                                value = a % b; return true;
                            case SyntaxKind.LeftShiftExpression:
                                if (b < 0 || b > 31) return false;
                                value = unchecked(a << b); return true;
                            case SyntaxKind.RightShiftExpression:
                                if (b < 0 || b > 31) return false;
                                value = a >> b; return true;
                            case SyntaxKind.BitwiseAndExpression: value = a & b; return true;
                            case SyntaxKind.BitwiseOrExpression: value = a | b; return true;
                            case SyntaxKind.ExclusiveOrExpression: value = a ^ b; return true;
                        }
                    }
                    catch (OverflowException) { return false; }
                    return false;
                }
        }
        return false;
    }

    public static ExpressionSyntax IntLiteral(int v)
    {
        if (v == int.MinValue) return SyntaxFactory.ParseExpression("(-2147483647 - 1)");
        if (v < 0)
            return SyntaxFactory.PrefixUnaryExpression(
                SyntaxKind.UnaryMinusExpression,
                SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(-v)));
        return SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(v));
    }

    // "Pure" = evaluating the expression cannot have side effects. Used to drop empty ifs.
    public static bool IsPure(ExpressionSyntax e)
    {
        e = Unparen(e);
        switch (e)
        {
            case LiteralExpressionSyntax _:
            case IdentifierNameSyntax _:
            case ThisExpressionSyntax _:
            case BaseExpressionSyntax _:
                return true;
            case PrefixUnaryExpressionSyntax pu:
                return (pu.IsKind(SyntaxKind.LogicalNotExpression) || pu.IsKind(SyntaxKind.UnaryMinusExpression) ||
                        pu.IsKind(SyntaxKind.UnaryPlusExpression) || pu.IsKind(SyntaxKind.BitwiseNotExpression))
                       && IsPure(pu.Operand);
            case BinaryExpressionSyntax be:
                return IsPure(be.Left) && IsPure(be.Right);
            case CastExpressionSyntax c:
                return IsPure(c.Expression);
        }
        return false;
    }

    public static bool IsDeadIf(StatementSyntax s)
    {
        if (!(s is IfStatementSyntax iff) || iff.Else != null) return false;
        if (!TryBool(iff.Condition, out bool cond) || cond) return false;
        return iff.Statement is EmptyStatementSyntax ||
               (iff.Statement is BlockSyntax b && b.Statements.All(x => x is EmptyStatementSyntax));
    }
}
