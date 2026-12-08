// Values (docs/design/SHIFT-6.md 6.3, tests 774-775): a constant through a virtual call. Every dispatch of Op.Run passes
// 3, so Sq.Run's argument is 3 and its error path (FailC) is never reached. Twin: Op2.Run is dispatched with 3 and with an
// input-dependent value, and P2.Run's error is taken, as in .NET. Several slots: Both.Run implements a virtual and an
// interface method; with 3 through both (Both), and with 3 and 9 (Mixed, whose error is taken).
using System;

abstract class Op { public abstract int Run(int k); }
sealed class Sq : Op { public override int Run(int k) { if (k != 3) Program.FailC(k); return k * k; } }

abstract class Op2 { public abstract int Run(int k); }
sealed class P2 : Op2 { public override int Run(int k) { if (k != 3) Program.FailD(k); return k + 1; } }
sealed class Q2 : Op2 { public override int Run(int k) => k * 10; }

interface IRun { int Go(int k); }
abstract class BaseRun { public abstract int Go(int k); }
sealed class Both : BaseRun, IRun { public override int Go(int k) { if (k != 3) Program.FailE(k); return k - 1; } }
interface IRun2 { int Go(int k); }
abstract class BaseRun2 { public abstract int Go(int k); }
sealed class Mixed : BaseRun2, IRun2 { public override int Go(int k) { if (k != 3) Program.FailF(k); return k - 2; } }

static class Program
{
    public static void FailC(int k) => throw new InvalidOperationException("C " + k);
    public static void FailD(int k) => throw new InvalidOperationException("D " + k);
    public static void FailE(int k) => throw new InvalidOperationException("E " + k);
    public static void FailF(int k) => throw new InvalidOperationException("F " + k);

    static Op s_op = new Sq();
    static Op2 s_p = new P2();
    static Op2 s_q = new Q2();

    static void Main(string[] args)
    {
        Console.WriteLine(s_op.Run(3));
        Console.WriteLine(s_op.Run(3) + s_op.Run(3));
        Console.WriteLine(s_p.Run(3));
        Console.WriteLine(s_q.Run(args.Length));
        try { Console.WriteLine(s_p.Run(args.Length + 7)); }
        catch (InvalidOperationException e) { Console.WriteLine("caught: " + e.Message); }

        var both = new Both();
        BaseRun br = both; IRun ir = both;
        Console.WriteLine(br.Go(3) + ir.Go(3));
        var mixed = new Mixed();
        BaseRun2 bm = mixed; IRun2 im = mixed;
        Console.WriteLine(bm.Go(3));
        try { Console.WriteLine(im.Go(9)); }
        catch (InvalidOperationException e) { Console.WriteLine("caught: " + e.Message); }
    }
}
