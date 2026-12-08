// live: 0
// Combined delegates copy their first delegate's target (Delegate.WithList, docs/design/SHIFT-5.md 2.2a): a Pipeline holds a
// combined Action<int> made of steps over short-lived Stage objects, each pointing at the pipeline that holds it (a cycle through
// the combined delegate's list and target). The pipelines and their stages are freed when let go; a long-lived Monitor holds a
// combined Action<int> of its own, of the same type, over itself and a static method.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Monitor { public int Ticks; public void Tick(int x) => Ticks += x; public static void Ignore(int x) { } }

sealed class Pipeline : Tracked { public Action<int>? Steps; public int Sum; }

sealed class Stage : Tracked
{
    public readonly int K;
    public Pipeline? Owner;
    public Stage(int k) { K = k; }
    public void Run(int x) { Owner!.Sum += x * K; }
}

static class Program
{
    static void Main()
    {
        var mon = new Monitor();
        Action<int> watch = mon.Tick;
        watch += Monitor.Ignore;
        watch += mon.Tick;
        long total = 0;
        for (int r = 0; r < 30; r++)
        {
            var pipes = new List<Pipeline>();
            for (int p = 0; p < 5; p++)
            {
                var pipe = new Pipeline();
                for (int s = 1; s <= 4; s++) { var st = new Stage(s + p) { Owner = pipe }; pipe.Steps += st.Run; }
                if (r % 3 == 0) pipe.Steps -= ((Stage)pipe.Steps!.GetInvocationList()[1].Target!).Run;
                pipes.Add(pipe);
            }
            foreach (var pipe in pipes) { pipe.Steps!(r + 1); watch(1); total += pipe.Sum + pipe.Steps.GetInvocationList().Length; }
            if (r % 10 == 9)
            {
                pipes.Clear();
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " live");
            }
        }
        Console.WriteLine(total + " " + mon.Ticks + " " + watch.GetInvocationList().Length);
    }
}
