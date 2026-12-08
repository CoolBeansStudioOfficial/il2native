// t804's defect through an opcode that throws by itself without an explicit throw or one of the casts, elements and fields whose
// MayThrow the summary already set: a FirstChanceException handler replaces the object a static holds while the caller has that
// object in a local it took from the static. The callee's only possible throws are an integer division by zero and a checked
// conversion that overflows (the throw helpers lowering calls for them), each caught in the callee. .NET's local keeps the first
// object alive across the call; a compiler that borrowed the local and gave the callee no throw edge would read a freed object, which
// the next allocation of the same size reuses. The callees stay calls (inlined, the caller's own field loads would
// carry the edges). The divisor and the value are read from statics, so nothing folds them.
using System;
using System.Runtime.CompilerServices;

sealed class Node
{
    public string Name;
    public int Mark;
    public Node(string name, int mark) { Name = name; Mark = mark; }
}

static class Program
{
    static Node s_node = new Node("first", 1);
    static bool s_armed;
    static int s_raised;
    static int s_divisor;
    static long s_wide = long.MaxValue;

    static void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
    {
        if (!s_armed) return;
        s_armed = false;
        s_raised++;
        s_node = new Node("replaced " + s_raised, 10 + s_raised);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Divide(int x)
    {
        try { s_armed = true; return x / s_divisor; }
        catch (DivideByZeroException) { return -1; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Narrow()
    {
        try { s_armed = true; return checked((int)s_wide); }
        catch (OverflowException) { return -2; }
    }

    static string RunDivide()
    {
        var n = s_node;
        int r = Divide(7);
        var reuse = new Node("third", 3);
        return n.Name + " " + n.Mark + " " + r + " / " + reuse.Name + " / " + s_node.Name;
    }

    static string RunNarrow()
    {
        var n = s_node;
        int r = Narrow();
        var reuse = new Node("fourth", 4);
        return n.Name + " " + n.Mark + " " + r + " / " + reuse.Name + " / " + s_node.Name;
    }

    static void Main()
    {
        AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
        Console.WriteLine("divide: " + RunDivide());
        Console.WriteLine("narrow: " + RunNarrow());
        Console.WriteLine("raised " + s_raised);
    }
}
