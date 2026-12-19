namespace Il2Native.IL.Tests;

/// <summary>SPEC 8 against the real CoreLib: in the default mode a NaN stored to memory has .NET's bits whatever the
/// arithmetic chose (Wasm/FloatStores.cs), and string.GetHashCode and System.HashCode use fixed seeds, the same whatever
/// the platform's randomness returns and whatever the program drew from it first. --no-determinism
/// (IL2NATIVE_NO_DETERMINISM=1) turns both off: the payload the arithmetic propagated is stored, and the seeds come from
/// the platform. In either mode the compiler's output is byte-identical from the same inputs. .NET is no oracle here (its
/// seeds are random and x64 keeps a NaN's payload), so the expected values are written out.</summary>
static class DeterminismChecks
{
    const string Program = """
        using System;
        static class P
        {
            static double[] s_d = new double[2];
            static float[] s_f = new float[2];
            static double Add(double x, double y) => x + y;
            static float AddF(float x, float y) => x + y;
            static void Main(string[] args)
            {
                // (a NaN with a payload: the engine's arithmetic propagates it, quieted; the store is what SPEC 8 governs)
                double nan = BitConverter.Int64BitsToDouble(0x7FF4000000000123L + s_d.Length - 2);
                float nanF = BitConverter.Int32BitsToSingle(0x7FA00123 + s_f.Length - 2);
                s_d[0] = Add(nan, 1.0);
                s_f[0] = AddF(nanF, 1.0f);
                Console.WriteLine("d " + BitConverter.DoubleToInt64Bits(s_d[0]).ToString("X16"));
                Console.WriteLine("f " + BitConverter.SingleToInt32Bits(s_f[0]).ToString("X8"));
                // (the program draws from the platform's randomness before its first hash: the seeds must not follow it)
                if (Environment.GetEnvironmentVariable("DRAW_FIRST") == "1") Console.WriteLine("drew " + (new Random().Next() >= 0));
                Console.WriteLine("s " + "il2native".GetHashCode());
                Console.WriteLine("h " + HashCode.Combine(1, 2, 3));
            }
        }
        """;

    public static void Run(Checks c)
    {
        c.Section("determinism (SPEC 8)");
        var dir = EndToEnd.FrameworkDir();
        if (dir == null) { c.Info("skipped: no framework (node tools/build-corelib.mjs)"); return; }
        var old = Environment.GetEnvironmentVariable("IL2NATIVE_NO_DETERMINISM");
        byte[] det, det2, loose, loose2;
        try
        {
            var refs = Directory.GetFiles(dir, "*.dll");
            var dll = Build.Compile("det_program", [Program], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(dir, "System.Private.CoreLib.dll")).ToArray());
            // (each compile in a fresh context, as each run of the command line is)
            byte[] Compile()
            {
                var ctx = new Il2Native.IL.Types.IlContext(TestConfiguration.Browser32);
                ctx.AddAssemblies(refs.Append(dll));
                ctx.SetCoreLib();
                var comp = new Il2Native.IL.Lower.IlCompiler(ctx, TestConfiguration.BuildTarget(), checkedBuild: EndToEnd.s_checked);
                if (File.Exists(Path.Combine(dir, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(dir, "il2native.natives.txt"));
                return EndToEnd.Dump("det_program", comp.Compile(ctx.Load("det_program").EntryPoint!));
            }
            Environment.SetEnvironmentVariable("IL2NATIVE_NO_DETERMINISM", null);
            det = Compile();
            det2 = Compile();
            Environment.SetEnvironmentVariable("IL2NATIVE_NO_DETERMINISM", "1");
            loose = Compile();
            loose2 = Compile();
        }
        finally { Environment.SetEnvironmentVariable("IL2NATIVE_NO_DETERMINISM", old); }
        c.True("the default mode's module is byte-identical from the same inputs", det.AsSpan().SequenceEqual(det2));
        c.True("--no-determinism's module is byte-identical from the same inputs", loose.AsSpan().SequenceEqual(loose2));
        c.True("--no-determinism makes another module", !det.AsSpan().SequenceEqual(loose));

        // (each module under two platform seeds, with and without a draw before the first hash)
        Dictionary<string, string> Lines(byte[] wasm, string name, string seed, bool drawFirst)
        {
            var oldSeed = Environment.GetEnvironmentVariable("IL2NATIVE_RANDOM_SEED");
            var oldDraw = Environment.GetEnvironmentVariable("DRAW_FIRST");
            Environment.SetEnvironmentVariable("IL2NATIVE_RANDOM_SEED", seed);
            Environment.SetEnvironmentVariable("DRAW_FIRST", drawFirst ? "1" : null);
            try
            {
                var r = new Dictionary<string, string>();
                foreach (var l in EndToEnd.Run(wasm, name, live: false).Split('\n'))
                    if (l.Length > 2 && l[1] == ' ') r[l[..1]] = l[2..];
                return r;
            }
            finally { Environment.SetEnvironmentVariable("IL2NATIVE_RANDOM_SEED", oldSeed); Environment.SetEnvironmentVariable("DRAW_FIRST", oldDraw); }
        }
        string Get(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "(none)";

        var a = Lines(det, "det_default", "1", false);
        var b = Lines(det, "det_default", "987654", true);
        c.Eq("default: a stored double NaN has .NET's bits", Get(a, "d"), "FFF8000000000000");
        c.Eq("default: a stored float NaN has .NET's bits", Get(a, "f"), "FFC00000");
        c.True($"default: string.GetHashCode is the same under another platform seed and after a draw ({Get(a, "s")}, {Get(b, "s")})", Get(a, "s") != "(none)" && Get(a, "s") == Get(b, "s"));
        c.True($"default: HashCode.Combine is the same under another platform seed and after a draw ({Get(a, "h")}, {Get(b, "h")})", Get(a, "h") != "(none)" && Get(a, "h") == Get(b, "h"));

        var la = Lines(loose, "det_loose", "1", false);
        var lb = Lines(loose, "det_loose", "987654", false);
        c.Eq("--no-determinism: the double NaN's propagated payload is stored", Get(la, "d"), "7FFC000000000123");
        c.Eq("--no-determinism: the float NaN's propagated payload is stored", Get(la, "f"), "7FE00123");
        c.True($"--no-determinism: string.GetHashCode follows the platform's seed ({Get(la, "s")}, {Get(lb, "s")})", Get(la, "s") != "(none)" && Get(lb, "s") != "(none)" && Get(la, "s") != Get(lb, "s"));
        c.True($"--no-determinism: HashCode.Combine follows the platform's seed ({Get(la, "h")}, {Get(lb, "h")})", Get(la, "h") != "(none)" && Get(lb, "h") != "(none)" && Get(la, "h") != Get(lb, "h"));
    }
}
