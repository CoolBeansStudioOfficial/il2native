// stackalloc memory lives until the method returns (ECMA-335 III.3.47), a catch in that method included: a catch puts
// the shadow stack pointer back below the method's last stackalloc, not to its frame, so the callees made after the
// catch do not take the buffer's memory (they did: the buffer was overwritten, and a span over it read out of bounds).
using System;

static unsafe class Program
{
    static int Thrower(int depth)
    {
        Span<int> local = stackalloc int[8];
        local[0] = depth;
        if (depth == 0) throw new InvalidOperationException("deep");
        return Thrower(depth - 1) + local[0];
    }

    static int Scribble(int depth)
    {
        Span<long> local = stackalloc long[16];
        local.Fill(-1);
        return depth == 0 ? (int)local[3] : Scribble(depth - 1) + (int)local[depth % 16];
    }

    static void Main()
    {
        for (int round = 0; round < 3; round++)
        {
            int* buf = stackalloc int[32];
            for (int i = 0; i < 32; i++) buf[i] = round * 100 + i;
            try { Thrower(4); }
            catch (InvalidOperationException e) { Console.WriteLine(round + ": " + e.Message); }
            Scribble(6);
            int sum = 0;
            for (int i = 0; i < 32; i++) sum += buf[i];
            Console.WriteLine(round + ": sum " + sum);
            try { Thrower(2); }
            catch (InvalidOperationException) { }
            Span<int> again = stackalloc int[4];
            again.Fill(7);
            Scribble(3);
            Console.WriteLine(round + ": " + buf[0] + " " + buf[31] + " " + again[0] + " " + again[3]);
        }
    }
}
