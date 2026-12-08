// f666 on a worker thread (the threaded build: the made instances' thread blocks hang from the worker's own list, at __tls_base).
// SPEC 5.4: the finalizer has its own [ThreadStatic] state, also for an instance of a generic type made at run time
// (MakeGenericType over a reference type: shared generic code, its thread statics in DynTypes' blocks of the calling thread).
// rt.fin_swap exchanges the thread's list of those blocks too (IL2NATIVE_NO_FIN_SWAP_MADE_TLS leaves them the interrupted
// thread's: the finalizer then sees main's 5 and main sees the finalizer's write).
using System;
using System.Runtime.CompilerServices;
using System.Threading;

public class Box<T>
{
    [ThreadStatic] public static int t_count;
    [ThreadStatic] public static string? t_text;
    public static string Show() => typeof(T).Name + " " + t_count + " " + (t_text ?? "null");
    public static void Set(int v, string s) { t_count = v; t_text = s; }
}

public class Watch<T>
{
    public static string? Seen;
    ~Watch()
    {
        Seen = Box<T>.Show();
        Box<T>.Set(Box<T>.t_count + 77, "finalizer's");
    }
}

public sealed class Alpha { }
public sealed class Beta { }

static class Program
{
    static Type Made(Type def, string name) => def.MakeGenericType(Type.GetType(name)!);
    static string Spell(string s, int extra) => s.Substring(0, 2) + new string(s[2], 1 + extra) + s.Substring(3);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Make(Type watch) { _ = Activator.CreateInstance(watch); }

    static void Main(string[] args)
    {
        var worker = new Thread(() => Run(args));
        worker.Start();
        worker.Join();
    }

    static void Run(string[] args)
    {
        GC.KeepAlive(new Type[] { typeof(Alpha), typeof(Beta) });
        foreach (var plain in new[] { "Alpha", "Beta" })
        {
            var name = Spell(plain, args.Length);
            var box = Made(typeof(Box<>), name);
            var watch = Made(typeof(Watch<>), name);
            box.GetMethod("Set")!.Invoke(null, new object[] { 5, "main's" });
            Make(watch);
            GC.Collect(); GC.WaitForPendingFinalizers();
            Console.WriteLine("finalizer saw " + watch.GetField("Seen")!.GetValue(null));
            Console.WriteLine("main has " + box.GetMethod("Show")!.Invoke(null, null));
            Make(watch);
            GC.Collect(); GC.WaitForPendingFinalizers();
            Console.WriteLine("finalizer again " + watch.GetField("Seen")!.GetValue(null));
            Console.WriteLine("main again " + box.GetMethod("Show")!.Invoke(null, null));
        }
    }
}
