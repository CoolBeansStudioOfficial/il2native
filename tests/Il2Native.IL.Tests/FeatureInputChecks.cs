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

        static string RunModule(CompileResult result, string name) =>
            EndToEnd.Run(EndToEnd.Dump("feature-input." + name, result.Module), "feature-input." + name, live: false).Trim();
    }
}
