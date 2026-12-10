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

    public static readonly ConstValue Unknown;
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
                    // uint/long values wrap modulo their width; only signed int is modelled.
                    if (!a.Int32) return ConstValue.Unknown;
                    if (pu.IsKind(SyntaxKind.UnaryMinusExpression)) return Int32Result(-a.Int);
                    if (pu.IsKind(SyntaxKind.UnaryPlusExpression)) return a;
                    if (pu.IsKind(SyntaxKind.BitwiseNotExpression)) return ConstValue.FromInt(~a.Int, true);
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

        // Comparisons use the exact long value. That matches C# for int/uint/long
        // operands, including the mixed int/uint case, which promotes to long.
        switch (k)
        {
            case SyntaxKind.LessThanExpression: return ConstValue.FromBool(a < b);
            case SyntaxKind.GreaterThanExpression: return ConstValue.FromBool(a > b);
            case SyntaxKind.LessThanOrEqualExpression: return ConstValue.FromBool(a <= b);
            case SyntaxKind.GreaterThanOrEqualExpression: return ConstValue.FromBool(a >= b);
            case SyntaxKind.EqualsExpression: return ConstValue.FromBool(a == b);
            case SyntaxKind.NotEqualsExpression: return ConstValue.FromBool(a != b);
        }

        // Arithmetic is modelled only for signed 32-bit operands: uint and long wrap
        // modulo their width, which the long accumulator does not represent. A result
        // outside int is rejected too: unchecked code would wrap and checked code would
        // throw, and this evaluator does not know the surrounding context.
        if (!i32) return ConstValue.Unknown;

        switch (k)
        {
            case SyntaxKind.AddExpression: return Int32Result(a + b);
            case SyntaxKind.SubtractExpression: return Int32Result(a - b);
            case SyntaxKind.MultiplyExpression: return Int32Result(a * b);
            case SyntaxKind.DivideExpression:
                if (b == 0 || (a == int.MinValue && b == -1)) return ConstValue.Unknown;
                return Int32Result(a / b);
            case SyntaxKind.ModuloExpression:
                if (b == 0 || (a == int.MinValue && b == -1)) return ConstValue.Unknown;
                return Int32Result(a % b);
            case SyntaxKind.LeftShiftExpression:
            case SyntaxKind.RightShiftExpression:
            case SyntaxKind.UnsignedRightShiftExpression:
                {
                    if (b < 0 || b > 31) return ConstValue.Unknown;
                    int ai = (int)a, sh = (int)b;
                    int res = k == SyntaxKind.LeftShiftExpression
                        ? unchecked(ai << sh)
                        : (k == SyntaxKind.RightShiftExpression ? ai >> sh : (int)((uint)ai >> sh));
                    return ConstValue.FromInt(res, true);
                }
            case SyntaxKind.BitwiseAndExpression: return ConstValue.FromInt(a & b, true);
            case SyntaxKind.BitwiseOrExpression: return ConstValue.FromInt(a | b, true);
            case SyntaxKind.ExclusiveOrExpression: return ConstValue.FromInt(a ^ b, true);
        }
        return ConstValue.Unknown;
    }

    private static ConstValue Int32Result(long v)
        => v < int.MinValue || v > int.MaxValue ? ConstValue.Unknown : ConstValue.FromInt(v, true);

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

    // "Pure" = evaluating the expression cannot have side effects and cannot throw.
    // Used to drop empty ifs and to duplicate proxy arguments.
    //
    // An identifier is only pure when the caller can prove it names a local/parameter
    // (identifierIsPure): a property getter may have side effects, and a bare name gives
    // no way to tell them apart syntactically. Casts are rejected as well - a cast can
    // run a user-defined conversion or throw in a checked context.
    public static bool IsPure(ExpressionSyntax e, Func<IdentifierNameSyntax, bool>? identifierIsPure = null,
                              Func<IdentifierNameSyntax, TypeSyntax?>? identifierType = null)
    {
        e = Unparen(e);
        switch (e)
        {
            case LiteralExpressionSyntax _:
            case ThisExpressionSyntax _:
            case BaseExpressionSyntax _:
                return true;
            case IdentifierNameSyntax id:
                return identifierIsPure != null && identifierIsPure(id);
            case PrefixUnaryExpressionSyntax pu:
                if (!(pu.IsKind(SyntaxKind.LogicalNotExpression) || pu.IsKind(SyntaxKind.BitwiseNotExpression) ||
                      pu.IsKind(SyntaxKind.UnaryPlusExpression) || pu.IsKind(SyntaxKind.UnaryMinusExpression)))
                    return false;
                // Unary minus can overflow in a checked context.
                if (pu.IsKind(SyntaxKind.UnaryMinusExpression) && InCheckedContext(pu)) return false;
                // A user-defined type can overload ! ~ + -, so both operands must be built-in.
                return IsBuiltInOperand(pu.Operand, identifierIsPure, identifierType);
            case BinaryExpressionSyntax be:
                return IsPureOperator(be) &&
                       IsBuiltInOperand(be.Left, identifierIsPure, identifierType) &&
                       IsBuiltInOperand(be.Right, identifierIsPure, identifierType);
        }
        return false;
    }

    // True when the operand is a literal, a nested expression over built-in values, or an
    // identifier whose declared type is a built-in type. This rejects user-defined operator
    // overloads (which may have side effects) instead of treating `a + b` as pure by syntax.
    private static bool IsBuiltInOperand(ExpressionSyntax e, Func<IdentifierNameSyntax, bool>? identifierIsPure,
                                         Func<IdentifierNameSyntax, TypeSyntax?>? identifierType)
    {
        e = Unparen(e);
        if (e is LiteralExpressionSyntax) return true;
        if (e is IdentifierNameSyntax id)
        {
            if (identifierIsPure == null || !identifierIsPure(id)) return false;
            if (identifierType == null) return false;
            return IsBuiltInType(identifierType(id));
        }
        if (e is PrefixUnaryExpressionSyntax || e is BinaryExpressionSyntax)
            return IsPure(e, identifierIsPure, identifierType);
        return false;
    }

    public static bool IsBuiltInType(TypeSyntax? type)
    {
        if (!(type is PredefinedTypeSyntax pt)) return false;
        switch (pt.Keyword.Kind())
        {
            case SyntaxKind.BoolKeyword:
            case SyntaxKind.CharKeyword:
            case SyntaxKind.SByteKeyword:
            case SyntaxKind.ByteKeyword:
            case SyntaxKind.ShortKeyword:
            case SyntaxKind.UShortKeyword:
            case SyntaxKind.IntKeyword:
            case SyntaxKind.UIntKeyword:
            case SyntaxKind.LongKeyword:
            case SyntaxKind.ULongKeyword:
            case SyntaxKind.FloatKeyword:
            case SyntaxKind.DoubleKeyword:
            case SyntaxKind.DecimalKeyword:
            case SyntaxKind.StringKeyword:
            case SyntaxKind.ObjectKeyword:
                return true;
        }
        return false;
    }

    private static bool IsPureOperator(BinaryExpressionSyntax be)
    {
        switch (be.Kind())
        {
            // Division and remainder can throw (division by zero) even when unchecked.
            case SyntaxKind.AddExpression:
            case SyntaxKind.SubtractExpression:
            case SyntaxKind.MultiplyExpression:
                return !InCheckedContext(be);
            case SyntaxKind.LeftShiftExpression:
            case SyntaxKind.RightShiftExpression:
            case SyntaxKind.UnsignedRightShiftExpression:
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
            case SyntaxKind.CoalesceExpression:
                return true;
        }
        return false;
    }

    private static bool InCheckedContext(SyntaxNode node)
    {
        for (var p = node.Parent; p != null; p = p.Parent)
            if (p is CheckedExpressionSyntax || p is CheckedStatementSyntax) return true;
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
