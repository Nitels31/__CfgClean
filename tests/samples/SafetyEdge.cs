// Safety / negative-control sample. Everything marked MUST STAY must remain byte-for-byte
// equivalent in meaning; only the explicitly marked MUST CHANGE cases may be rewritten.
using System;
using System.Collections.Generic;

namespace SampleLike
{
    internal sealed class SafetyEdge
    {
        private int field;

        // 1) MUST STAY: local is reassigned later
        public int Reassigned()
        {
            int n = 5;
            n = 6;
            return n;
        }

        // 2) MUST STAY: local is incremented
        public int Incremented()
        {
            int n = 5;
            n++;
            return n;
        }

        // 3) MUST STAY: local passed by out
        public int OutUse()
        {
            int n = 5;
            TryGet(out n);
            return n;
        }

        private static bool TryGet(out int v)
        {
            v = 1;
            return true;
        }

        // 4) MUST STAY: state machine with a cycle
        public int Cycle()
        {
            int s = 0;
            while (true)
            {
                switch (s)
                {
                    case 0:
                        s = 1;
                        continue;
                    case 1:
                        s = 0;
                        continue;
                }
                break;
            }
            return 0;
        }

        // 5) MUST STAY: state variable is read after the loop
        public int UsedAfter()
        {
            int s = 0;
            while (true)
            {
                switch (s)
                {
                    case 0:
                        s = 1;
                        continue;
                    case 1:
                        return 5;
                }
                break;
            }
            return s;
        }

        // 6) MUST STAY: state variable is read before the loop
        public int UsedBefore()
        {
            int s = 0;
            Console.WriteLine(s);
            while (true)
            {
                switch (s)
                {
                    case 0:
                        return 1;
                }
                break;
            }
            return 0;
        }

        // 7) MUST CHANGE: state declaration is separated from the loop by other locals
        public int LocalsBetween()
        {
            int s = 0;
            int a = 10;
            string label = "x";
            while (true)
            {
                switch (s)
                {
                    case 0:
                        a += 5;
                        s = 1;
                        continue;
                    case 1:
                        return a + label.Length;
                }
                break;
            }
        }

        // 8) MUST CHANGE: constant switch whose section declares a local
        public int SwitchWithLocal()
        {
            switch (3)
            {
                case 3:
                    int q = 40;
                    return q + 2;
                default:
                    return 0;
            }
        }

        // 9) MUST STAY: integer overflow must not be folded incorrectly
        public int Overflow()
        {
            int big = 2000000000 + 2000000000;
            return big;
        }

        // 10) MUST STAY: targeted label after a return must survive
        public int GotoDead(int x)
        {
            if (x > 0) goto Used;
            return 1;
            Used:
            return 2;
        }

        // 11) MUST CHANGE: var constant local
        public int VarConst()
        {
            var n = 42;
            return n * 2;
        }

        // 12) MUST CHANGE: bool constant local reveals while(false)
        public int BoolLoop()
        {
            bool run = false;
            while (run)
            {
                field++;
            }
            return field;
        }

        // 13) MUST CHANGE: constant local becomes a constant switch selector
        public int LocalSwitch()
        {
            int k = 2;
            switch (k)
            {
                case 2:
                    return 20;
                default:
                    return 0;
            }
        }

        // 14) MUST STAY: instance proxy is not inlined (only static proxies are)
        private int InstAdd(int a, int b)
        {
            return a + b;
        }

        private int InstProxy(int a, int b)
        {
            return InstAdd(a, b);
        }

        public int UseInst(int x)
        {
            return InstProxy(x, 1);
        }

        // 15) MUST STAY: const local captured inside a nested lambda declared later
        public Func<int> CapturedLater()
        {
            int n = 5;
            Func<int> f = () => n + 1;
            return f;
        }
    }
}
