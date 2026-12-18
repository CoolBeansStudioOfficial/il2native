namespace Il2Native.IL.Tests;

/// <summary>SPEC 11.1.5: a hello-world module is smaller than NetWasm's, raw bytes, through the library API as the command line
/// compiles it (shipped build, the defaults). NetWasm's Console.WriteLine(42) is 25,691 bytes (its count of 2026-12-08); both
/// hello worlds, the number and the text, are held under it.</summary>
static class SizeChecks
{
    const int NetWasmHello = 25_691;

    public static void Run(Checks c)
    {
        c.Section("size: hello world under NetWasm's (SPEC 11.1.5)");
        var fw = RuntimePrograms.Dir();
        if (fw == null) { c.Info("no artifacts/framework (node tools/build-corelib.mjs): skipped"); return; }
        if (EndToEnd.s_checked) { c.Info("the checked build: the bar is the shipped build's, skipped"); return; }
        var refs = Directory.GetFiles(fw, "*.dll");
        foreach (var (name, source) in new[]
        {
            ("hello42", "static class Program { static void Main() { System.Console.WriteLine(42); } }"),
            ("hellotext", "static class Program { static void Main() { System.Console.WriteLine(\"Hello, World!\"); } }"),
        })
        {
            var dir = Path.Combine(Build.Dir, "size-" + name);
            var dll = Build.Compile(name, [source], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray(), dir: dir);
            var result = Il2NativeCompiler.Compile(new CompileOptions { MainAssembly = dll, Framework = fw, Assemblies = [] }, TestConfiguration.NewBackEnd());
            if (!result.Success) { c.True($"{name} compiles: " + string.Join("; ", result.Diagnostics), false); continue; }
            c.True($"{name}: {result.Module.Length:N0} bytes, under NetWasm's {NetWasmHello:N0}", result.Module.Length < NetWasmHello);
        }
    }
}
