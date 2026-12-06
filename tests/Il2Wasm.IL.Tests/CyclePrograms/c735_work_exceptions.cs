// live: 1
// The work pattern (c730) with errors (docs/design/SHIFT-5.md 2.3, Exception._innerException): a phase reports what it cannot compile
// by throwing an exception that carries the work node and the type-system method, wrapped by an outer exception at the phase's
// boundary and caught there. The type system keeps only the messages. The exceptions and what they carry are freed with the phase.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Context { public MethodRec[] Methods = new MethodRec[6]; public List<string> Errors = new(); public Exception Last; }
class MethodRec { public Context Ctx; public string Name; public bool Bad; }

class Node : Tracked { public Node Next; public Body Body; public MethodRec Callee; }
class Body : Tracked { public Node First; public MethodRec Method; }
class CompileError : Exception
{
    public readonly Node At; public readonly MethodRec Method;
    public CompileError(string message, Node at, MethodRec m, Exception inner = null) : base(message, inner) { At = at; Method = m; }
}
class PhaseError : Exception { public readonly Body Body; public PhaseError(string message, Body body, Exception inner) : base(message, inner) { Body = body; } }

static class P
{
    static Context s_ctx;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Context Open()
    {
        var c = new Context();
        for (int i = 0; i < c.Methods.Length; i++) c.Methods[i] = new MethodRec { Ctx = c, Name = "M" + i, Bad = i % 3 == 2 };
        c.Last = new InvalidOperationException("startup");   // a library exception the type system keeps
        return c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Check(Node n)
    {
        if (n.Callee.Bad)
        {
            try { throw new InvalidOperationException("cannot call " + n.Callee.Name); }
            catch (InvalidOperationException e) { throw new CompileError("in " + n.Body.Method.Name, n, n.Callee, e); }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Body Lower(Context c, MethodRec m, int size)
    {
        var b = new Body { Method = m };
        Node prev = null;
        for (int i = 0; i < size; i++)
        {
            var n = new Node { Body = b, Callee = c.Methods[(i + m.Name.Length) % c.Methods.Length] };
            if (prev != null) prev.Next = n; else b.First = n;
            prev = n;
        }
        try { for (var n = b.First; n != null; n = n.Next) Check(n); }
        catch (CompileError e) { throw new PhaseError("phase failed", b, e); }
        return b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Phase(Context c, int phase)
    {
        int ok = 0;
        foreach (var m in c.Methods)
        {
            try { Lower(c, m, 2 + phase); ok++; }
            catch (PhaseError e)
            {
                var ce = (CompileError)e.InnerException;
                c.Errors.Add($"{e.Message}: {ce.Message}: {ce.InnerException.Message} ({ce.At.Callee.Name}, {e.Body.Method.Name})");
            }
        }
        return ok;
    }

    static int Settle()
    {
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        return Tracked.Live;
    }

    static void Main()
    {
        s_ctx = Open();
        for (int phase = 0; phase < 4; phase++)
            Console.WriteLine($"phase {phase}: {Phase(s_ctx, phase)} compiled, work objects live after it: {Settle()}");
        Console.WriteLine(s_ctx.Errors.Count + " errors; first: " + s_ctx.Errors[0] + "; " + s_ctx.Last.Message);
        s_ctx.Methods = null;
        Console.WriteLine("at the end: " + Settle());
    }
}
