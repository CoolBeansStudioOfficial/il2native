// Constant propagation (Reach/Sccp.cs): an operation whose one operand is its absorbing element gives that element
// whatever the other operand is: x and 0 is 0, x or all ones is all ones, x times 0 is 0. Here the constant operand is
// only known after propagation (a method that returns a constant), the other one only at run time.
// IL2NATIVE_ABSORBING_FOLDS_BREAK=1 (the rule broken: or with 0 is taken as absorbing too) folds x or 0 to 0, so the
// module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

static class P
{
    static readonly int[] s_vals = [5, 12, -3, 40];

    static int Zero() => 0;
    static int Ones() => -1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Mix(int x) => (x | Zero()) + (x & Zero()) * 7 + (x * Zero()) + ((x | Ones()) == -1 ? 1000 : 0);

    static void Main(string[] args)
    {
        var outs = new int[s_vals.Length];
        for (int i = 0; i < s_vals.Length; i++) outs[i] = Mix(s_vals[i] + args.Length);
        Console.WriteLine("mix " + string.Join(",", outs));
        long big = s_vals[1] + args.Length;
        Console.WriteLine("wide " + (big | (long)Zero()) + " " + (big & (long)Zero()));
    }
}
