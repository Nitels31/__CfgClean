using System;

namespace SampleLike
{
    internal sealed class MemberNames
    {
        private int n = 7;

        // must become: return this.n + (5);
        public int FieldVsLocal()
        {
            int n = 5;
            return this.n + n;
        }

        // local unused; declaration may go, this.n must stay
        public int FieldOnly()
        {
            int n = 5;
            return this.n + 1;
        }

        // named argument name must stay, value must be substituted
        public int NamedArg()
        {
            int n = 5;
            return F(n: n);
        }

        private static int F(int value)
        {
            return value;
        }
    }

    internal sealed class T
    {
    }

    internal sealed class TypeVsLocal
    {
        // local T must be substituted, but the type T in "T x" must stay
        public int M()
        {
            int T = 5;
            T x = null;
            return T + (x == null ? 1 : 0);
        }
    }
}
