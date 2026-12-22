using Il2Native.IL.Reach;

namespace Il2Native.IL.Tests;

static class FeatureInputChecks
{
    const string Source = """
        using System;
        using System.Diagnostics.CodeAnalysis;

        static class P
        {
            [FeatureSwitchDefinition("Il2Native.Tests.BuildSwitch")]
            static bool Enabled => AppContext.TryGetSwitch("Il2Native.Tests.BuildSwitch", out bool on) && on;
            static void Main() => Console.WriteLine(Enabled ? "enabled" : "disabled");
        }
        """;

    const string ThreadModeSource = """
        using System;
        using System.Runtime.CompilerServices;
        using Il2Native.Runtime;

        static class P
        {
            static readonly bool Captured = Policy();
            [MethodImpl(MethodImplOptions.NoInlining)]
            static bool Policy() => Rt.NoThreads();
            static int Main() => (Captured ? 2 : 0) + (Policy() ? 1 : 0);
        }
        """;

    internal static void Run(Checks c)
    {
        c.Section("feature switches: the driver passes an immutable configuration to each build");
        var fw = RuntimePrograms.Dir();
        if (fw == null) { c.Info("no artifacts/framework (node tools/build-corelib.mjs): skipped"); return; }
        var dir = Path.Combine(Build.Dir, "feature-input-isolation-" + Environment.ProcessId);
        var dll = Build.Compile("feature-input", [Source], Directory.GetFiles(fw, "*.dll"), dir: dir);
        var config = Path.ChangeExtension(dll, ".runtimeconfig.json");
        var options = new CompileOptions { MainAssembly = dll, Framework = fw, Assemblies = [], Checked = EndToEnd.s_checked };
        var mode = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE");
        var cache = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_DIR");
        try
        {
            Environment.SetEnvironmentVariable("IL2NATIVE_CACHE", "on");
            Environment.SetEnvironmentVariable("IL2NATIVE_CACHE_DIR", Path.Combine(dir, "cache"));
            File.WriteAllText(config, "{}");
            var baseline = Compile();
            File.WriteAllText(config, """
                {"runtimeOptions":{"configProperties":{"Il2Native.Tests.BuildSwitch":true,"System.Globalization.Invariant":false}}}
                """);
            var policy = Features.FromRuntimeConfig(config);
            var enabled = Compile();
            File.WriteAllText(config, "{}");
            var after = Compile();
            var store = Path.Combine(dir, "cache");
            if (ImportCache.On)
                c.True("the persistent import cache keeps both feature configurations separate",
                    Directory.Exists(store) && Directory.EnumerateDirectories(store).Count() >= 2);
            c.True("a build override neither mutates defaults nor overrides the fixed invariant CoreLib",
                policy.Bool("Il2Native.Tests.BuildSwitch") == true && policy.Bool("System.Globalization.Invariant") == true &&
                Features.Default.Bool("Il2Native.Tests.BuildSwitch") == null);
            var defaultOutput = RunModule(baseline, "default");
            var enabledOutput = RunModule(enabled, "custom");
            c.True($"the same assembly reads its own build switch (default: {defaultOutput}; custom: {enabledOutput})",
                defaultOutput == "disabled" && enabledOutput == "enabled");
            c.True("a default build after a custom build matches the first default build byte-for-byte and by source map",
                after.Module.AsSpan().SequenceEqual(baseline.Module) && after.SourceMap == baseline.SourceMap &&
                RunModule(after, "again") == "disabled");

            var threadMode = Build.Compile("thread-mode", [ThreadModeSource], Directory.GetFiles(fw, "*.dll"), dir: dir);
            CompileResult CompileThreadMode(bool noThreads) => Il2NativeCompiler.Compile(new()
            {
                MainAssembly = threadMode, Framework = fw, Assemblies = [],
                Checked = EndToEnd.s_checked, NoThreads = noThreads
            }, TestConfiguration.NewBackEnd());
            var threadStore = Path.Combine(dir, "thread-cache");
            Environment.SetEnvironmentVariable("IL2NATIVE_CACHE_DIR", threadStore);
            var ordinary = CompileThreadMode(false);
            var single = CompileThreadMode(true);
            var ordinaryAgain = CompileThreadMode(false);
            var singleAgain = CompileThreadMode(true);
            var ordinaryResult = ordinary.Success ? ResultCode(ordinary, "threaded-policy") : -1;
            var singleResult = single.Success ? ResultCode(single, "single-policy") : -1;
            c.True($"compiler instances fold their own thread policy (ordinary: {ordinaryResult}; single: {singleResult})",
                ordinaryResult == 0 && singleResult == 3);
            c.True("repeated interleaved builds reproduce each thread policy byte-for-byte and by source map",
                ordinaryAgain.Success && singleAgain.Success && ordinary.Module.AsSpan().SequenceEqual(ordinaryAgain.Module) &&
                single.Module.AsSpan().SequenceEqual(singleAgain.Module) && ordinary.SourceMap == ordinaryAgain.SourceMap &&
                single.SourceMap == singleAgain.SourceMap);
            if (ImportCache.On)
                c.True("opposing thread policies use separate persistent import configurations",
                    Directory.Exists(threadStore) && Directory.EnumerateDirectories(threadStore).Count() >= 2);

            var checkedSource = ThreadModeSource.Replace("Rt.NoThreads()", "Rt.Checked()", StringComparison.Ordinal);
            var checkedDll = Build.Compile("checked-policy", [checkedSource], Directory.GetFiles(fw, "*.dll"), dir: dir);
            var checkedStore = Path.Combine(dir, "checked-cache");
            Environment.SetEnvironmentVariable("IL2NATIVE_CACHE_DIR", checkedStore);
            CompileResult CheckPolicy(bool enabled) => Il2NativeCompiler.Compile(new()
            {
                MainAssembly = checkedDll, Framework = fw, Assemblies = [], Checked = enabled
            }, TestConfiguration.NewBackEnd());
            var checkedFirst = CheckPolicy(true);
            var shipped = CheckPolicy(false);
            var checkedAgain = CheckPolicy(true);
            var shippedAgain = CheckPolicy(false);
            var checkedCode = checkedFirst.Success ? ResultCode(checkedFirst, "checked-policy") : -1;
            var shippedCode = shipped.Success ? ResultCode(shipped, "shipped-policy") : -1;
            c.True($"the initializer and runtime see the requested check mode (checked: {checkedCode}; shipped: {shippedCode})",
                checkedCode == 3 && shippedCode == 0);
            c.True("alternating checked and shipped builds reproduces both artifacts and source maps",
                checkedAgain.Success && shippedAgain.Success && checkedFirst.Module.AsSpan().SequenceEqual(checkedAgain.Module) &&
                shipped.Module.AsSpan().SequenceEqual(shippedAgain.Module) && checkedFirst.SourceMap == checkedAgain.SourceMap &&
                shipped.SourceMap == shippedAgain.SourceMap);
            if (ImportCache.On)
                c.True("checked and shipped builds do not share a persistent import configuration",
                    Directory.Exists(checkedStore) && Directory.EnumerateDirectories(checkedStore).Count() >= 2);
        }
        finally
        {
            Environment.SetEnvironmentVariable("IL2NATIVE_CACHE", mode);
            Environment.SetEnvironmentVariable("IL2NATIVE_CACHE_DIR", cache);
        }

        CompileResult Compile()
        {
            var result = Il2NativeCompiler.Compile(options, TestConfiguration.NewBackEnd());
            if (!result.Success) throw new InvalidOperationException(string.Join("; ", result.Diagnostics));
            return result;
        }

        static int ResultCode(CompileResult result, string name)
        {
            var artifact = Path.Combine(Build.Dir, name + ".wasm");
            File.WriteAllBytes(artifact, result.Module);
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("node",
                [Path.Combine(EndToEnd.RepoRoot, "host", "run.mjs"), artifact]))!;
            if (process.WaitForExit(60_000)) return process.ExitCode;
            process.Kill();
            return -1;
        }

        static string RunModule(CompileResult result, string name) =>
            EndToEnd.Run(EndToEnd.Dump("feature-input." + name, result.Module), "feature-input." + name, live: false).Trim();
    }
}
