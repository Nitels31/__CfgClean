// Regression cases for unsound folds. Nothing here may change meaning.
internal static class SoundnessEdge
{
    // May become "if (!c) { r = 7; }" - never an unconditional "r = 7;".
    public static int EmptyThen(bool c)
    {
        int r = 0;
        if (c)
        {
        }
        else
        {
            r = 7;
        }
        return r;
    }

    // Must stay: ~0u is 4294967295u and 0u - 1u wraps to 4294967295u.
    public static int UnsignedBits()
    {
        if (~0u == 4294967295u) return 1;
        return 2;
    }

    public static int UnsignedSub()
    {
        if (0u - 1u == 4294967295u) return 1;
        return 2;
    }

    // The const local may be substituted, but the if must not be folded:
    // int addition wraps at runtime (k + 1 is int.MinValue, not a positive long).
    public static int IntOverflow()
    {
        int k = 2147483647;
        if (k + 1 > 0) return 1;
        return 2;
    }

    // Must stay: the condition can throw (division by zero).
    public static void ThrowingCondition(int x, int y)
    {
        if (x / y == 0)
        {
        }
    }

    // Must stay: a property getter has side effects.
    private static int counter;

    private static bool Flag
    {
        get { counter++; return true; }
    }

    public static int PropertySideEffect()
    {
        if (Flag)
        {
        }
        return counter;
    }

    // Must stay: (d + 1) + 2 is not always d + 3 in IEEE double arithmetic.
    public static double FloatChain(int n, double d)
    {
        if (n >= 0)
        {
            d = d + 1;
            d = d + 2;
        }
        return d;
    }
}
