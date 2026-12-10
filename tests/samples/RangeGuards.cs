using System;

namespace RangeTests
{
    internal sealed class Ranges
    {
        // MUST STAY: with only a lower bound, v += 9 can wrap past int.MaxValue
        // (v == int.MaxValue wraps negative), so the inner guard is not implied.
        // A known upper bound that rules out the wrap would let it fold (see Upper).
        public static int Sandwich(int v)
        {
            if (v >= 8)
            {
                v = v + 9;
                if (v >= 10)
                {
                    v = v + 11;
                    if (v >= 12)
                    {
                        return v;
                    }
                    else
                    {
                        return -1;
                    }
                }
                else
                {
                    return -2;
                }
            }
            return -3;
        }

        // MUST STAY: +1 does not reach the 10 threshold.
        public static int NotEnough(int v)
        {
            if (v >= 8)
            {
                v = v + 1;
                if (v >= 10) { return 1; }
                else { return 0; }
            }
            return 2;
        }

        // MUST STAY: a loop can add arbitrary amounts, so the range must be forgotten.
        public static int AfterLoop(int v, int n)
        {
            if (v >= 8)
            {
                for (int i = 0; i < n; i++) { v = v + 100; }
                if (v >= 1000) { return 1; }
                else { return 0; }
            }
            return 2;
        }

        // SHOULD collapse: both branches leave v above 50.
        public static int Merge(int c, int v)
        {
            if (c > 0) { v = 200; }
            else { v = 300; }
            if (v > 50) { return v; }
            return -1;
        }

        // MUST STAY: one branch leaves v small.
        public static int Merge2(int c, int v)
        {
            if (c > 0) { v = 0; }
            else { v = 300; }
            if (v > 50) { return v; }
            return -1;
        }

        // MUST STAY: v-- invalidates the lower bound.
        public static int Decrement(int v)
        {
            if (v >= 8)
            {
                v--;
                if (v >= 10) { return 1; }
                return 0;
            }
            return 2;
        }

        // MUST STAY: v is captured by a lambda.
        public static int Captured(int v)
        {
            if (v >= 8)
            {
                Func<int> f = () => v;
                v = v + 9;
                if (v >= 10) { return f(); }
                return 0;
            }
            return 2;
        }

        // MUST STAY: v is passed by reference.
        public static int ByRef(int v)
        {
            if (v >= 8)
            {
                Bump(ref v);
                if (v >= 10) { return 1; }
                return 0;
            }
            return 2;
        }

        private static void Bump(ref int x) { x += 100; }

        // SHOULD collapse: an upper bound plus v += 2 still satisfies v <= 10.
        public static int Upper(int v)
        {
            if (v <= 5)
            {
                v = v + 2;
                if (v <= 10) { return 1; }
                return 0;
            }
            return 2;
        }

        // MUST STAY: the property read in the condition must not be dropped.
        private static int Prop => 0;

        public static int SideEffect(int v)
        {
            if (v >= 8)
            {
                if (Prop == 0 || v >= 0) { return 1; }
                return 0;
            }
            return 2;
        }
    }
}
