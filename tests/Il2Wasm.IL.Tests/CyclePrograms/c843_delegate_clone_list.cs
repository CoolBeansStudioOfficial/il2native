// live: 0
// B8 (SHIFT-5.md 2.9, C4): a delegate's copy (Delegate.Clone, a MemberwiseClone) keeps its own invocation list: null for a
// delegate never combined, the same list for a combined one. A Job holds a Func<string> over itself and a clone of it, and a
// Pipeline holds a combined Action<int> over its stages and that delegate's clone; the stages point back at the pipeline.
// Everything is freed with its group, and the clones run as .NET's (the same targets, the same order).
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Job : Tracked
{
    public readonly string Name;
    public Func<string>? Describe, Copy;
    public Job(string n) { Name = n; Describe = Text; Copy = (Func<string>)Describe.Clone(); }
    string Text() => "job " + Name;
}

sealed class Stage : Tracked
{
    public readonly int K;
    public readonly Pipeline Owner;
    public Stage(int k, Pipeline p) { K = k; Owner = p; }
    public void Run(int x) { Owner.Acc = Owner.Acc * 7 + x * K; }
}

sealed class Pipeline : Tracked
{
    public long Acc;
    public Action<int>? All, AllCopy;
    public readonly List<Stage> Stages = new();
    public Pipeline(int n)
    {
        for (int i = 1; i <= n; i++) { var s = new Stage(i, this); Stages.Add(s); All += s.Run; }
        AllCopy = (Action<int>)All!.Clone();
    }
}

static class Program
{
    static void Main()
    {
        long total = 0;
        var names = new List<string>();
        for (int r = 0; r < 12; r++)
        {
            var j = new Job("j" + r);
            if (names.Count < 4) names.Add(j.Copy!() + "/" + j.Describe!());
            var p = new Pipeline(3 + r % 3);
            p.All!(r);
            p.AllCopy!(r + 1);
            total += p.Acc + (p.AllCopy!.GetInvocationList().Length == p.Stages.Count ? 1 : 0);
            if (r % 4 == 3)
            {
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " live");
            }
        }
        Console.WriteLine(total);
        Console.WriteLine(string.Join(" ", names));
    }
}
