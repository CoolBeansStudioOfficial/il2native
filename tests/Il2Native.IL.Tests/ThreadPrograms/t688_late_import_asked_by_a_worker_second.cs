// worker-runs: System.RuntimeType.get_TypeId
// late-requesters: System.RuntimeType.get_TypeId 2
// A method only lowering calls, asked for by two methods: Activator.CreateInstance<T>() lowers to a call of
// RuntimeType.get_TypeId (Lower/Activation.cs), which the IL does not call; each instantiation asks for it. The method that
// asks first runs on the main thread only, the one that asks second on a worker only: the analysis gets an edge from every
// method that asks (before, from the first only: a late method that main-only code asks for first and a worker's code asks
// for again stayed outside the worker's closure). The requesters are checked too: both instantiations, and the runtime's
// own code that asks.
using System;
using System.Threading;

class Made { public int Value = 7; }
class Other { public int Value = 8; }

static class Program
{
    static int MainOnly() => Activator.CreateInstance<Made>().Value;
    static int WorkerOnly() => Activator.CreateInstance<Other>().Value + 1;

    static void Main()
    {
        Console.WriteLine("main: " + MainOnly());
        int fromWorker = 0;
        var t = new Thread(() => fromWorker = WorkerOnly());
        t.Start();
        t.Join();
        Console.WriteLine("worker: " + fromWorker);
    }
}
