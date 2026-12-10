// Regression cases for the semantic bugs fixed in the "soundness" pass.
// Every method here must keep its original behaviour after cleaning.
internal static class RegressionCritical
{
    private static int counter;

    // An empty while (true) is an infinite loop, not a no-op.
    public static void NeverReturns()
    {
        while (true)
        {
        }
    }

    // RangeFold must forget the old range when a tuple deconstruction writes a local.
    public static int TupleDeconstruction(int x)
    {
        int a = x;
        int b = 0;
        if (a >= 8)
        {
            (a, b) = (3, b);
            if (a >= 8) return 1;
        }
        return 2;
    }

    // Tuple assignment targets are writes, not value reads.
    public static int TupleTarget()
    {
        int a = 7;
        int b = 0;
        (a, b) = (b, a);
        return a;
    }

    // A goto label may share a name with a constant local; the goto target must not be
    // replaced by the constant.
    public static int GotoLabel()
    {
        int target = 1;
        if (target == 1) goto target;
        return 0;
    target:
        return target;
    }

    // `var c = 'a'` is a char, not an int. Replacing it changes overload resolution.
    public static string VarChar()
    {
        var c = 'a';
        return PickChar(c);
    }

    private static string PickChar(char c) => "char";
    private static string PickChar(int i) => "int";

    // `var s = (short)1` is a short, not an int.
    public static string VarShort()
    {
        var s = (short)1;
        return PickShort(s);
    }

    private static string PickShort(short s) => "short";
    private static string PickShort(int i) => "int";

    // `x & -1` promotes uint to long; dropping it would change the result type.
    public static string IdentityUInt(uint x)
    {
        return PickUInt(x & -1);
    }

    private static string PickUInt(long v) => "long";
    private static string PickUInt(uint v) => "uint";

    // A proxy returns long, so the implicit int -> long return conversion must survive.
    public static string ProxyConversion(byte b)
    {
        return PickProxy(ShiftZero(b));
    }

    private static long ShiftZero(int x) => x << 0;
    private static string PickProxy(long v) => "long";
    private static string PickProxy(int v) => "int";

    // A user-defined operator may have side effects; an empty if must not be dropped.
    internal struct Evil
    {
        public static bool operator ==(Evil a, Evil b)
        {
            counter++;
            return true;
        }

        public static bool operator !=(Evil a, Evil b) => false;
        public override bool Equals(object? o) => false;
        public override int GetHashCode() => 0;
    }

    public static int OperatorSideEffect(Evil a, Evil b)
    {
        if (a == b)
        {
        }
        return counter;
    }

    // The conditional transition reads the state local. The state machine must not be
    // unrolled while still removing that local.
    public static int StateSelfRef(bool c)
    {
        int state = 0;
        while (true)
        {
            switch (state)
            {
                case 0:
                    state = (state == 0 ? 1 : 2);
                    continue;
                case 1:
                    return 10;
                case 2:
                    return 20;
            }
            break;
        }
        return -1;
    }
}
