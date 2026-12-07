// Negative cases: these constructs must NOT be rewritten (safety guards).
// This file must stay valid C# 7.3.
using System;

internal static class CleanupExtensions
{
    public static int Twice(this CleanupGuards guards, int value)
    {
        return value * 2;
    }
}

internal class CleanupGuards
{
    private int value = 3;

    // this.Twice is an extension method: removing "this." would stop it binding.
    public int UseExtension(int x)
    {
        return this.Twice(x);
    }

    // the parameter shadows the field, so "this." is required.
    public int Shadow(int value)
    {
        return this.value + value;
    }

    // a continue inside a nested if is not a trailing loop jump.
    public int KeepContinue(int n)
    {
        int sum = 0;
        while (n > 0)
        {
            n--;
            if (n == 2)
            {
                sum = sum + 100;
                continue;
            }
            sum = sum + n;
        }
        return sum;
    }

    // a real loop with continue must stay a loop.
    public int RealLoop(int n)
    {
        int sum = 0;
        while (true)
        {
            if (n <= 0)
            {
                return sum;
            }
            sum = sum + n;
            n = n - 1;
            continue;
        }
    }

    // the label is used by a goto that cannot be removed.
    public int KeepLabel(int n)
    {
        if (n > 0)
        {
            goto done;
        }
        n = 7;
    done:
        return n;
    }

    // "!!flag" is only folded when flag is a known bool local.
    public bool DoubleNegation(bool flag)
    {
        return !!flag;
    }

    public string Multiline()
    {
        return @"first

third";
    }
}
