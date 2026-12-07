// Low-risk cleanup patterns. Expected results are documented in README.md.
// This file must stay valid C# 7.3.
using System;

internal class CleanupPatterns
{
    private int _field = 1;

    public bool IsPositive(int value)
    {
        if (value > 0)
        {
            return true;
        }
        return false;
    }

    public bool IsNegative(int value)
    {
        if (value < 0)
        {
            return false;
        }
        else
        {
            return true;
        }
    }

    public int WithThis(int value)
    {
        int local = value;
        return this._field + local;
    }

    public int LoopOnce(int value)
    {
        while (true)
        {
            value = value + 1;
            break;
        }
        return value;
    }

    public int LoopReturn(int value)
    {
        while (true)
        {
            return value * 2;
        }
    }

    public int TrailingContinue(int value)
    {
        int total = 0;
        while (value > 0)
        {
            total = total + value;
            value = value - 1;
            continue;
        }
        return total;
    }

    public int ElseAfterReturn(int value)
    {
        if (value > 10)
        {
            return 1;
        }
        else
        {
            return 2;
        }
    }

    public int GotoFallthrough(int value)
    {
        value = value + 1;
        goto next;
    next:
        return value;
    }

    public int GotoKept(int value)
    {
        if (value > 0)
        {
            goto skip;
        }
        value = 5;
    skip:
        return value;
    }

    public int Machine(int mode)
    {
        int state = 0;
        int result = 0;
        while (true)
        {
            switch (state)
            {
                case 0:
                    result = 1;
                    state = mode > 0 ? 1 : 2;
                    continue;
                case 1:
                    result = result + 10;
                    return result;
                case 2:
                    result = result + 20;
                    return result;
            }
        }
    }

    public int MachineIfElse(int mode)
    {
        int state = 0;
        int result = 0;
        while (true)
        {
            switch (state)
            {
                case 0:
                    result = 1;
                    if (mode > 0)
                    {
                        state = 1;
                    }
                    else
                    {
                        state = 2;
                    }
                    continue;
                case 1:
                    result = result + 10;
                    return result;
                case 2:
                    result = result + 20;
                    return result;
            }
        }
    }

    public int MachineNested(int a, int b)
    {
        int state = 0;
        while (true)
        {
            switch (state)
            {
                case 0:
                    state = a > 0 ? 1 : 2;
                    continue;
                case 1:
                    state = b > 0 ? 3 : 4;
                    continue;
                case 2:
                    return 20;
                case 3:
                    return 30;
                case 4:
                    return 40;
            }
            break;
        }
        return -1;
    }
}
