// Constant propagation (Reach/Sccp.cs): an and of a non-negative range with a mask folds to 0 when every value of the
// range lies below the mask's lowest set bit (no value has a bit of the mask); otherwise the and is only bounded.
// IL2NATIVE_MASK_FOLD_BREAK=1 (the rule broken: the range need only lie below the mask's value) folds 0..3 and 6 to 0,
// although 3 and 6 is 2: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

static class P
{
    static readonly int[] s_bits = [0, 1, 1, 0];

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Pick(int bit)
    {
        int r = 1;
        if (bit != 0) r = 3;
        // (r is 1 or 3: and 4 folds to 0 by the rule; and 6 and and 10 keep the bit 2)
        return (r & 4) * 100 + (r & 6) * 10 + (r & 10);
    }

    static void Main(string[] args)
    {
        var outs = new int[s_bits.Length];
        for (int i = 0; i < s_bits.Length; i++) outs[i] = Pick(s_bits[i] + args.Length);
        Console.WriteLine("pick " + string.Join(",", outs));
        long w = args.Length == 0 ? 7L : 5L;
        Console.WriteLine("wide " + (w & 8L) + " " + (w & 12L) + " " + (w & 24L));
    }
}
