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
        CheckPresenceOnly(c, fw, refs);
        if (info.GetMethods().Any(m => m.GetName() == "AssemblyAttributeDataRows"))
            CheckMetadataOnly(c, fw, refs);
    }

    static void CheckPresenceOnly(Checks c, string fw, string[] refs)
    {
        const string source = """
            using System;
            [assembly: PresenceOnly]
            public sealed class PresenceOnlyAttribute : Attribute
            {
                public PresenceOnlyAttribute() => throw new ApplicationException("IsDefined must not make an attribute");
            }
            static class P
            {
                static void Main() => Console.WriteLine(typeof(P).Assembly.IsDefined(typeof(PresenceOnlyAttribute), false));
            }
            """;
        const string name = "assembly-attribute-presence";
        var dll = Build.Compile(name, [source], refs);
        var backend = new Observe(TestConfiguration.NewBackEnd());
        var result = Il2NativeCompiler.Compile(new() { MainAssembly = dll, Framework = fw, Assemblies = [], Checked = EndToEnd.s_checked }, backend);
        c.True("assembly attribute presence does not require a factory or constructor",
            result.Success && backend.Input is { } output && !output.Functions.Any(f =>
                f.Name.Contains("PresenceOnlyAttribute", StringComparison.Ordinal) &&
                (f.Name.StartsWith("attribute ", StringComparison.Ordinal) || f.Name.Contains("..ctor(", StringComparison.Ordinal))));
        if (result.Success)
            c.Eq("assembly IsDefined matches .NET",
                EndToEnd.Run(result.Module, name, false), Build.Oracle(name, source));
    }

    static void CheckMetadataOnly(Checks c, string fw, string[] refs)
    {
        const string source = """
            using System;
            using System.Diagnostics.CodeAnalysis;
            using System.Reflection;
            [assembly: Marker(17, "AssemblyMetadataRoot", Label = "kept")]
            public static class AssemblyMetadataRoot
            {
                public static int KeptByAttribute() => 42;
            }
            public sealed class MarkerAttribute : Attribute
            {
                public MarkerAttribute(int n, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] string typeName) =>
                    throw new ApplicationException("metadata must not call the constructor");
                public string Label { get => ""; set => throw new ApplicationException("metadata must not call the setter"); }
            }
            static class P
            {
                static void Main()
                {
                    foreach (var row in typeof(P).Assembly.GetCustomAttributesData())
                    {
                        if (row.AttributeType != typeof(MarkerAttribute)) continue;
                        Console.WriteLine(row.AttributeType.Name);
                        Console.WriteLine(row.ConstructorArguments[0].Value);
                        var typeName = (string)row.ConstructorArguments[1].Value!;
                        Console.WriteLine(typeName);
                        // Inspect the retained metadata, not the method body.
                        // This program never invokes the method.
                        var target = Type.GetType(typeName, throwOnError: true)!;
                        foreach (var member in target.GetMethods(BindingFlags.Public | BindingFlags.Static))
                            Console.WriteLine(member.Name);
                        Console.WriteLine(row.NamedArguments[0].MemberName + "=" + row.NamedArguments[0].TypedValue.Value);
                    }
                }
            }
            """;
        const string name = "assembly-attribute-metadata";
        var dll = Build.Compile(name, [source], refs);
        var backend = new Observe(TestConfiguration.NewBackEnd());
        var result = Il2NativeCompiler.Compile(new()
        {
            MainAssembly = dll, Framework = fw, Assemblies = [], Checked = EndToEnd.s_checked,
        }, backend);
        c.True("reading assembly attribute metadata does not emit the attribute's factory, constructor or setter",
            result.Success && backend.Input is { } module && !module.Functions.Any(f =>
                f.Name.Contains("MarkerAttribute", StringComparison.Ordinal) &&
                (f.Name.StartsWith("attribute ", StringComparison.Ordinal) ||
                 f.Name.Contains("..ctor(", StringComparison.Ordinal) || f.Name.Contains(".set_Label(", StringComparison.Ordinal))));
        c.True("reflection metadata does not retain the annotated method's executable body without an invocation",
            result.Success && backend.Input is { } input && !input.Functions.Any(f =>
                f.Name.Contains("AssemblyMetadataRoot.KeptByAttribute(", StringComparison.Ordinal)));
        if (result.Success)
            c.Eq("assembly attribute data matches .NET without invoking the constructor or setter",
                EndToEnd.Run(result.Module, name, false), Build.Oracle(name, source));
    }
}