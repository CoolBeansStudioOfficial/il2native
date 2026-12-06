// live: 0
// Delegate targets by creation through Combine and Remove (docs/design/SHIFT-5.md 2.2a): a long-lived Bus's event takes handlers
// over a long-lived Log and, for a while, over short-lived Sessions; a Session points at the bus and at its partner (a cycle of
// sessions). The sessions' handlers are removed again, and each round's sessions are freed while the bus and its log live on.
// The invocation order, Remove's last-match rule and GetInvocationList are as .NET's.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Log { public readonly List<string> Lines = new(); public void Write(string s) { if (Lines.Count < 12) Lines.Add("log " + s); } }

sealed class Bus
{
    public event Action<string>? Message;
    public int Count => Message?.GetInvocationList().Length ?? 0;
    public void Send(string s) => Message?.Invoke(s);
}

sealed class Session : Tracked
{
    public readonly int Id;
    public Bus? Home;
    public Session? Partner;
    public int Seen;
    public Session(int id) { Id = id; }
    public void On(string s) { Seen += s.Length + Id; }
}

static class Program
{
    static int Round(Bus bus, int round)
    {
        var sessions = new List<Session>();
        for (int i = 0; i < 6; i++)
        {
            var a = new Session(round * 10 + i);
            a.Home = bus;
            if (sessions.Count > 0) { a.Partner = sessions[^1]; sessions[^1].Partner = a; }
            sessions.Add(a);
            bus.Message += a.On;
        }
        bus.Send("round " + round);
        int during = bus.Count;
        // (the same handler twice, then removed once: Remove takes the last occurrence)
        bus.Message += sessions[0].On;
        bus.Message -= sessions[0].On;
        foreach (var s in sessions) bus.Message -= s.On;
        bus.Send("after " + round);
        int seen = 0;
        foreach (var s in sessions) seen += s.Seen;
        return seen * 100 + during;
    }

    static void Main()
    {
        var log = new Log();
        var bus = new Bus();
        bus.Message += log.Write;
        long total = 0;
        for (int r = 0; r < 25; r++)
        {
            total += Round(bus, r);
            if (r % 8 == 7)
            {
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " sessions live, " + bus.Count + " handlers");
            }
        }
        Console.WriteLine(total);
        foreach (var l in log.Lines) Console.WriteLine(l);
    }
}
