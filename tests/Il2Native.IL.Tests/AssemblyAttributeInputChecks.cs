using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

internal static class AssemblyAttributeInputChecks
{
    const string Source = """
        using System;
        using System.Reflection;
        [assembly: AssemblyDescription("read only through an attribute query")]

        static class P
        {
            static void Main()
            {
                var a = typeof(P).Assembly;
                Console.WriteLine(a.GetName().Name!.Length > 0);
                Console.WriteLine(typeof(AssemblyDescriptionAttribute).Name);
            }
        }
        """;

    sealed class Observe(IBackEnd actual) : IBackEnd
    {
        internal LowModuleView? Input { get; private set; }
        public BackEndConfiguration Configure() => actual.Configure();
        public NativeLibraryFiles FindNativeLibraries(string dir) => actual.FindNativeLibraries(dir);
        public BackEndOutput Compile(LowModuleView module, BackEndOptions options)
        {
            Input = module;
            return actual.Compile(module, options);
        }
    }

    internal static void Run(Checks c)
    {
        c.Section("assembly names do not demand executable attribute factories");
        if (RuntimePrograms.Dir() is not { } fw) { c.Info("no framework, skipped"); return; }
        var refs = Directory.GetFiles(fw, "*.dll");
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs);
        ctx.SetCoreLib();
        if (ctx.SystemModule.GetType("Il2Native.Runtime"u8, "TypeInfo"u8, throwIfNotFound: false) is not MetadataType info ||
            !info.GetMethods().Any(m => m.GetName() == "AssemblyAttributeRows"))
        {
            c.Info("framework predates separated assembly attribute rows, skipped");
            return;
        }
        const string name = "assembly-name-demand";
        var dll = Build.Compile(name, [Source], refs);
        var backend = new Observe(TestConfiguration.NewBackEnd());
        var result = Il2NativeCompiler.Compile(new() { MainAssembly = dll, Framework = fw, Assemblies = [], Checked = EndToEnd.s_checked }, backend);
        c.True("the actual low module has no factory for the named but unqueried assembly attribute",
            result.Success && backend.Input is { } input &&
            !input.Functions.Any(f => f.Name.StartsWith("attribute ", StringComparison.Ordinal) &&
                f.Name.Contains("AssemblyDescriptionAttribute", StringComparison.Ordinal)));
        if (result.Success)
            c.Eq("assembly name lookup and the attribute type name match .NET",
                EndToEnd.Run(result.Module, name, false), Build.Oracle(name, Source));
    }
}