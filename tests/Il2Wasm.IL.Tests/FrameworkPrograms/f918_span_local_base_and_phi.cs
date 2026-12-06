// A span local read at the top of a loop before it is written again, over an array that also flows into a phi
// (`keep`): the array is the span's base for the next iteration's read, kept across the back edge, and the phi's copy
// of it must still be counted. The legitimate side of f586's rule (a constructor on the span local's address is a
// write into it).
using System;
static class P
{
    static int[] Make(int k) => k == 1 ? new int[] { 5 } : new int[] { k, k, k };
    static void Main()
    {
        ReadOnlySpan<int> s = default;
        int[] keep = null;
        int sum = 0;
        for (int k = 0; k < 4; k++)
        {
            sum += s.Length > 0 ? s[0] : -1;
            int[] a = Make(k);
            s = new ReadOnlySpan<int>(a);
            if ((k & 1) == 0) keep = a; else keep = new int[] { 9, 9 };
            sum += keep[0] + keep.Length;
            Console.WriteLine(sum);
        }
        Console.WriteLine(s[0] + keep.Length);
    }
}
