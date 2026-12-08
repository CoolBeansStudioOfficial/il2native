using System.Diagnostics;
using System.Reflection;

namespace Il2Native.IL.Tests;

/// <summary>The compiler's own speed rules change how fast it compiles, never what: each has its IL2NATIVE_NO_* switch, and the
/// module is byte-identical with and without it. The switches are read once per process, so each compile is a child process
/// (this binary's "framework" mode) with its own environment. The rules: the pure calls' memo keyed by the arguments' values
/// rather than their joined text (PureCalls.ArgsKey), a refused preinit's resume merged with the rest of the lowering's
/// (Dependencies.cs), the bitset liveness (Ir/LiveSets.cs), a feature's restart that stays threaded (Threads.cs), the bodies' keys hashed on every core
/// (Forwards.cs BodyKey.Each), the low passes that change one body run on every core (LowPasses.cs), the reflectable closure's
/// index of arrays and pointers by element (Runtime2.cs), the keys' pooled place tables (BodyKey.RentPlaces) and the memoized
/// unions of interned sets (Memory/Facts.cs SetPool.Join) and the dataflow engine's pooled read and op lists (Engine.cs) and the
/// write sets past the cap made from their keys alone (Memory/Owners.cs FinishWrites), and the engine's set cells answering
/// membership from their hash sets (Engine.MemberList), and the first-chance feature predicted from a library's references
/// (Threads.cs ClosureRefersTo; a guess the first solve does not confirm compiles again without it).
/// (The discovery rounds, IL2NATIVE_DISCOVERY_ROUNDS=1, are not among them: they change the module.)
/// The programs: f110 refuses a preinitialized static (the merged resume) and calls pure methods; the threaded one below
/// starts a thread and handles first-chance exceptions.</summary>
static class SpeedSwitchChecks
{
    static readonly string[] s_switches =
    [
        "IL2NATIVE_NO_PURE_ARG_KEYS", "IL2NATIVE_NO_MERGED_RESUMES", "IL2NATIVE_NO_FAST_LIVENESS", "IL2NATIVE_NO_THREADED_FEATURE_RESTART",
        "IL2NATIVE_NO_PARALLEL_KEYS", "IL2NATIVE_NO_PARALLEL_LOW", "IL2NATIVE_NO_KNOWN_INDEX", "IL2NATIVE_NO_KEY_POOL", "IL2NATIVE_NO_JOIN_MEMO", "IL2NATIVE_NO_CTX_POOL", "IL2NATIVE_NO_FAST_WRITES", "IL2NATIVE_NO_SET_INDEX", "IL2NATIVE_NO_FEATURE_PREDICTION", "IL2NATIVE_NO_ALIAS_SHAPES",
    ];

    const string Threaded = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        static class P
        {
            sealed class Node { public Node Next; public int V; }
            static readonly Node s_ring = MakeRing();
            static Node MakeRing() { var a = new Node { V = 1 }; var b = new Node { V = 2, Next = a }; a.Next = b; return a; }
            static readonly Dictionary<string, int> s_map = new() { ["a"] = 1, ["b"] = 2 };
            static int s_seen;
            static void Main()
            {
                AppDomain.CurrentDomain.FirstChanceException += (_, e) => Interlocked.Increment(ref s_seen);
                int sum = 0;
                var t = new Thread(() => { for (int i = 0; i < 1000; i++) Interlocked.Add(ref sum, i); });
                t.Start();
                t.Join();
                try { throw new InvalidOperationException("x"); } catch (InvalidOperationException) { }
                Console.WriteLine($"{sum} {s_ring.Next.V} {s_map["b"]} {s_seen}");
            }
        }
        """;

    public static void Run(Checks c)
    {
        c.Section("speed switches (the module is the same with each speed rule off)");
        var dir = EndToEnd.FrameworkDir();
        if (dir == null) { c.Info("skipped: no framework (node tools/build-corelib.mjs)"); return; }
        var tmp = Path.Combine(Path.GetTempPath(), "il2native-speed-" + Environment.ProcessId);
        Directory.CreateDirectory(tmp);
        try
        {
            var threaded = Path.Combine(tmp, "speed_threaded.cs");
            File.WriteAllText(threaded, Threaded);
            foreach (var src in new[] { Build.Here("FrameworkPrograms/f110_preinit_data.cs"), threaded })
            {
                var name = Path.GetFileNameWithoutExtension(src);
                var on = Compile(c, dir, src, Path.Combine(tmp, name + ".on.wasm"), []);
                var off = Compile(c, dir, src, Path.Combine(tmp, name + ".off.wasm"), s_switches);
                if (on == null || off == null) continue;
                c.True($"{name}: byte-identical with every speed rule off ({on.Length} bytes)", on.AsSpan().SequenceEqual(off));
            }
        }
        finally { try { Directory.Delete(tmp, true); } catch (IOException) { } }
    }

    static byte[]? Compile(Checks c, string dir, string src, string output, string[] switches)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!) == "dotnet") psi.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        foreach (var a in new[] { "framework", dir, src, output }) psi.ArgumentList.Add(a);
        foreach (var s in s_switches) psi.Environment.Remove(s);
        foreach (var s in switches) psi.Environment[s] = "1";
        var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        _ = outTask.Result;
        bool ok = p.ExitCode == 0 && File.Exists(output);
        c.True($"{Path.GetFileName(output)}: compiled ({(switches.Length > 0 ? "switches on" : "defaults")})", ok);
        if (!ok) { c.Info(err.Length > 2000 ? err[..2000] : err); return null; }
        return File.ReadAllBytes(output);
    }
}
