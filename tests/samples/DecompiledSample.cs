// Realistic, self-contained C# 7.3 "decompiled / obfuscated" sample.
// It intentionally mixes cases that MUST be transformed with cases that MUST stay intact.
// No engine references are needed: the deobfuscator works syntactically.
using System;
using System.Collections.Generic;

namespace SampleLike
{
    internal sealed class DeobfuscationSample
    {
        private int counter;

        // A) deterministic state machine -> must flatten into straight-line code
        public int FlattenMe(int value)
        {
            int state = 0;
            int acc = 0;
            while (true)
            {
                switch (state)
                {
                    case 0:
                        acc = value * 2;
                        state = 1;
                        continue;
                    case 1:
                        acc += 7;
                        state = 2;
                        continue;
                    case 2:
                        return acc;
                }
                break;
            }
        }

        // B) acyclic conditional transition -> flattened into if/else (SafeStateMachineBranch)
        public int Conditional(int value)
        {
            int state = 0;
            while (true)
            {
                switch (state)
                {
                    case 0:
                        if (value > 0)
                        {
                            state = 1;
                        }
                        else
                        {
                            state = 2;
                        }
                        continue;
                    case 1:
                        return value;
                    case 2:
                        return -value;
                }
                break;
            }
        }

        // C) real loop with switch on a variable -> must NOT be touched
        public int RealLoop(int n)
        {
            while (true)
            {
                switch (n)
                {
                    case 0:
                        return 10;
                    default:
                        n--;
                        if (n < 0) return 0;
                        break;
                }
                if (n == 3) break;
            }
            return n;
        }

        // D) constant if/else -> only the taken branch remains
        public int ConstIf()
        {
            if (3 * 7 == 21)
            {
                return 1;
            }
            else
            {
                return 2;
            }
        }

        // E) constant ternary + literal arithmetic -> folded
        public int ConstTernary()
        {
            int a = (3 * 7) ^ 5;
            int b = false ? 100 : 200;
            return a + b;
        }

        // F) constant switch outside while(true) -> replaced by the taken section
        public string ConstSwitch(int tag)
        {
            switch (2)
            {
                case 1:
                    return "one";
                case 2:
                    return "two";
                default:
                    return "other";
            }
        }

        // G) dead code after return -> removed
        public int Dead()
        {
            return 1;
            counter = 99;
            Console.WriteLine("never");
        }

        // H) while(false) and do/while(false) -> removed / turned into a block
        public void EmptyLoops()
        {
            while (false)
            {
                Console.WriteLine("never");
            }
            do
            {
                counter++;
            }
            while (false);
        }

        // I) do/while(false) with continue -> must stay (continue binds to this loop)
        public int DoContinue()
        {
            int i = 0;
            do
            {
                i++;
                if (i < 3) continue;
            }
            while (false);
            return i;
        }

        // J) constant locals -> substituted and removed, then folded
        public int ConstLocals()
        {
            int n = 5;
            int m = 2;
            bool flag = true;
            if (flag) return n + m;
            return m;
        }

        // K) goto label -> label and code must be preserved
        public int WithGoto(int x)
        {
            if (x > 0) goto Pos;
            x = 1;
            Pos:
            return x;
        }

        // L) trivial static proxy -> inlined only when --proxy is enabled
        private static int Add(int a, int b)
        {
            return a + b;
        }

        private static int AddProxy(int a, int b)
        {
            return Add(a, b);
        }

        public int UseProxy(int x)
        {
            return AddProxy(x, 3);
        }

        // M) empty constructs -> removed where safe
        public void Empties(bool c)
        {
            ;
            {
            }
            if (c)
            {
            }
            else
            {
            }
        }

        // N) nameof(x) must not be rewritten when a constant local x is substituted
        public string NameOfLocal()
        {
            int n = 5;
            string s = nameof(n);
            return s;
        }

        // O) lambda capture -> the captured local must NOT be removed or substituted
        public Func<int> Captured()
        {
            int n = 5;
            return () => n;
        }

        // P) ref/out use -> the local must NOT be removed or substituted
        public int RefUse()
        {
            int n = 5;
            Bump(ref n);
            return n;
        }

        private static void Bump(ref int x)
        {
            x = x + 1;
        }

        // Q) nested state dispatch inside a non-leading switch -> must stay
        public int NonLeadingSwitch(int k)
        {
            int total = 0;
            while (true)
            {
                total++;
                switch (k)
                {
                    case 0:
                        return total;
                    default:
                        if (total > 5) break;
                        k--;
                        continue;
                }
                break;
            }
            return total;
        }
    }
}
