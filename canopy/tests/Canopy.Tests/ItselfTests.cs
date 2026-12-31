using System.Collections.Immutable;
using System.Runtime.Loader;
using Canopy;
using Canopy.Compiler;
using Canopy.Compiler.Plan;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CanopyTests;

/// <summary>Canopy's compiler has rules of its own, so it builds itself.</summary>
public class ItselfTests
{
    static string Folder([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "../../src/Canopy.Compiler"));

    /// <summary>What a Canopy makes of a project, by the names of the files.</summary>
    static (Compilation Compilation, ImmutableSortedDictionary<string, string> Files) Made(IIncrementalGenerator canopy, CSharpCompilation project, CSharpParseOptions options)
    {
        var driver = CSharpGeneratorDriver.Create([canopy.AsSourceGenerator()], parseOptions: options).RunGeneratorsAndUpdateCompilation(project, out var compilation, out var failures);
        // The compiler has more kernels for cards than a project may have without saying so, which is a warning. It crashing is one too.
        Assert.DoesNotContain(failures, f => f.Severity == DiagnosticSeverity.Error || f.Id == "CS8785");
        return (compilation, driver.GetRunResult().Results.Single().GeneratedSources.ToImmutableSortedDictionary(s => s.HintName, s => s.SourceText.ToString()));
    }

    static readonly CSharpParseOptions Options = new(LanguageVersion.CSharp14);

    /// <summary>The project of the compiler.</summary>
    /// <param name="change">What to change in each of its files.</param>
    /// <param name="more">Another file.</param>
    static CSharpCompilation Project(Func<string, string> change, string more = "")
    {
        var options = Options;
        var sources = Directory.GetFiles(Folder(), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
        const string Usings = "global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;";
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is var name && (name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) || p == typeof(Table<>).Assembly.Location))
            .Select(p => MetadataReference.CreateFromFile(p));
        var compiling = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, deterministic: true);
        return CSharpCompilation.Create("Canopy.Compiler", [.. sources.Select(f => CSharpSyntaxTree.ParseText(change(File.ReadAllText(f)), options, f)), CSharpSyntaxTree.ParseText(Usings, options), CSharpSyntaxTree.ParseText(more, options)], references, compiling);
    }

    /// <summary>What the compiler reads out of itself, as its project file says: the frames of its kernels and what was measured.</summary>
    static IEnumerable<ResourceDescription> Resources => new[] { "Rules/Frames.bin", "Division/Measured.txt" }
        .Select(file => new ResourceDescription("Canopy.Compiler." + file.Replace('/', '.'), () => File.OpenRead(Path.Combine(Folder(), file)), isPublic: true));

    static System.Reflection.Assembly Loaded(Compilation compilation)
    {
        var next = new AssemblyLoadContext("the next Canopy", isCollectible: true);
        using var image = new MemoryStream();
        var built = compilation.Emit(image, manifestResources: Resources);
        Assert.True(built.Success, string.Join("\n", built.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        image.Position = 0;
        return next.LoadFromStream(image);
    }

    static IIncrementalGenerator CompilerIn(System.Reflection.Assembly assembly) => (IIncrementalGenerator)Activator.CreateInstance(assembly.GetType("Canopy.Compiler.CanopyGenerator")!)!;

    /// <summary>
    /// The compiler as this Canopy builds it, but for one thing: its rules run on whatever device is chosen. That takes a while, so it is done once.
    /// </summary>
    internal static readonly Lazy<(CSharpCompilation Project, ImmutableSortedDictionary<string, string> Files, System.Reflection.Assembly Compiler)> Next = new(() =>
    {
        // Every run of a program of the compiler goes through DeviceOfRuns, which is of no effect while the device is the single core.
        const string Run = "var result = run(options);";
        var project = Project(
            text => text.Replace("Device.SingleCore", "global::Canopy.Compiler.DeviceOfRuns.Device", StringComparison.Ordinal)
                .Replace(Run, "var result = global::Canopy.Compiler.DeviceOfRuns.Run(run, options);", StringComparison.Ordinal),
            DeviceOfRuns);
        Assert.Contains(project.SyntaxTrees, tree => tree.ToString().Contains("DeviceOfRuns.Run(run, options)", StringComparison.Ordinal));
        var (compilation, files) = Made(new CanopyGenerator(), project, Options);
        return (project, files, Loaded(compilation));
    });

    /// <summary>
    /// What the next compiler has besides its own files: the device that its rules run on, and, where that is not the single core, a run on
    /// the single core too, so that a card that computes something else is caught at the program of the compiler where it first does.
    /// </summary>
    const string DeviceOfRuns = """
        namespace Canopy.Compiler
        {
            public static class DeviceOfRuns
            {
                public static global::Canopy.Device Device = global::Canopy.Device.SingleCore;

                // Who wants to see the runs of the rules, which then keep every table.
                public static global::System.Action<object> Seen;

                /// <summary>The first program of the compiler whose output differs from the single core's, and where. Null if none has.</summary>
                public static string Difference;

                public static global::Canopy.RunResult<O> Run<O>(global::System.Func<global::Canopy.RunOptions, global::Canopy.RunResult<O>> run, global::Canopy.RunOptions options) where O : class
                {
                    var result = run(Seen == null ? options : options with { Capture = true });
                    Seen?.Invoke(result);
                    var device = Device;
                    if (Difference != null || device == global::Canopy.Device.SingleCore || result.Status != global::Canopy.RunStatus.Done) return result;
                    try
                    {
                        Device = global::Canopy.Device.SingleCore;
                        var one = Done(run, false);
                        var differ = one == null ? null : Outputs(result.Output, one.Output);
                        if (differ == null) return result;

                        // Again with every table kept, to say which of them differ.
                        var all = Done(run, true);
                        Device = device;
                        var card = Done(run, true);
                        Difference = typeof(O).DeclaringType.Name + ": " + differ + (all == null || card == null ? "" : Facts(card, all));
                    }
                    finally
                    {
                        Device = device;
                    }

                    return result;
                }

                static global::Canopy.RunResult<O> Done<O>(global::System.Func<global::Canopy.RunOptions, global::Canopy.RunResult<O>> run, bool capture) where O : class
                {
                    for (long room = 1L << 28; room <= 1L << 32; room <<= 2)
                    {
                        var result = run(new global::Canopy.RunOptions { Capture = capture, Memory = room });
                        while (result.Status != global::Canopy.RunStatus.Done && result.Next != null) result = run(result.Next);
                        if (result.Status == global::Canopy.RunStatus.Done) return result;
                        if (result.Status != global::Canopy.RunStatus.NeedsMoreRoom) break;
                    }

                    return null;
                }

                static string Outputs(object card, object one)
                {
                    foreach (var property in card.GetType().GetProperties())
                    {
                        var (a, b) = (property.GetValue(card), property.GetValue(one));
                        if (a is global::System.ReadOnlyMemory<byte> text)
                        {
                            var other = (global::System.ReadOnlyMemory<byte>)b;
                            var same = global::System.MemoryExtensions.CommonPrefixLength(text.Span, other.Span);
                            if (same != text.Length || same != other.Length) return property.Name + " differs from byte " + same + " on, " + text.Length + " bytes here and " + other.Length + " on the single core";
                        }
                        else if (Rows(property.Name, a, b) is { } differ) return differ;
                    }

                    return null;
                }

                static string Rows(string name, object card, object one)
                {
                    if (card is not global::System.Collections.IEnumerable here || one is not global::System.Collections.IEnumerable there) return null;
                    var (a, b) = (global::System.Linq.Enumerable.ToList(global::System.Linq.Enumerable.Cast<object>(here)), global::System.Linq.Enumerable.ToList(global::System.Linq.Enumerable.Cast<object>(there)));
                    var at = 0;
                    while (at < a.Count && at < b.Count && a[at].ToString() == b[at].ToString()) at++;
                    if (at == a.Count && at == b.Count) return null;
                    return name + " differs from row " + at + " on, " + a.Count + " rows here and " + b.Count + " on the single core: "
                        + (at < a.Count ? a[at].ToString() : "nothing") + " for " + (at < b.Count ? b[at].ToString() : "nothing");
                }

                static string Facts<O>(global::Canopy.RunResult<O> card, global::Canopy.RunResult<O> one) where O : class
                {
                    var said = "";
                    var method = typeof(global::Canopy.RunResult<O>).GetMethod("Table");
                    foreach (var table in typeof(DeviceOfRuns).Assembly.GetTypes())
                    {
                        if (!table.IsValueType || table.IsGenericType) continue;
                        try
                        {
                            var rows = method.MakeGenericMethod(table);
                            if (Rows(table.Name, rows.Invoke(card, null), rows.Invoke(one, null)) is { } differ) said += "\n  " + differ;
                        }
                        catch (global::System.Reflection.TargetInvocationException)
                        {
                            // Not a table of this run.
                        }
                    }

                    return said == "" ? "\n  every table is the same" : "\n  tables, in no particular order:" + said;
                }
            }
        }
        """;

    [Fact]
    [Trait("Takes", "Long")]
    public void Canopy_builds_itself()
    {
        // This Canopy builds the next one, and that one writes the same.
        var (project, first, next) = Next.Value;
        Assert.Contains(first.Keys, name => name.EndsWith(".Pipeline.g.cs", StringComparison.Ordinal));
        var (_, second) = Made(CompilerIn(next), project, Options);
        Assert.Equal(first.Keys, second.Keys);
        foreach (var (name, text) in first) Assert.True(text == second[name], $"{name} differs.");
    }

    /// <summary>What the plans of the compiler's own rules say is known holds in what scalar execution makes of them, as they build a program.</summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void What_is_known_of_the_rules_of_the_compiler_holds()
    {
        var assembly = Next.Value.Compiler;
        var chosen = assembly.GetType("Canopy.Compiler.DeviceOfRuns")!;
        var program = CSharpCompilation.Create(
            "Program", [CSharpSyntaxTree.ParseText(Small, Options), CSharpSyntaxTree.ParseText("global using System; global using Canopy;", Options)], Next.Value.Project.References,
            new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var runs = new List<object>();
        try
        {
            chosen.GetField("Device")!.SetValue(null, Device.Scalar);
            chosen.GetField("Seen")!.SetValue(null, (Action<object>)(run =>
            {
                if ((RunStatus)run.GetType().GetProperty("Status")!.GetValue(run)! == RunStatus.Done) runs.Add(run);
            }));
            Made(CompilerIn(assembly), program, Options);
        }
        finally
        {
            chosen.GetField("Seen")!.SetValue(null, null);
            chosen.GetField("Device")!.SetValue(null, Device.SingleCore);
        }

        Assert.NotEmpty(runs);
        var claimed = 0;
        // One run of each pipeline: the definition of a plan is slow.
        foreach (var run in runs.DistinctBy(run => run.GetType()))
        {
            var pipeline = run.GetType().GetGenericArguments()[0].DeclaringType!;
            Agreement.Check(pipeline, run, 1);
            claimed += PlanText.Read<Canopy.Compiler.Plan.Pipeline>((string)pipeline.GetProperty("Plan")!.GetValue(null)!).Contents.Knows.Count;
        }

        Assert.NotEqual(0, claimed);
    }

    /// <summary>The compiler's own rules, which are programs that somebody needs, translate a program on each card as they do on one core.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    [Trait("Takes", "Long")]
    public void Its_rules_agree_on_cards()
    {
        if (Environment.GetEnvironmentVariable("CANOPY_CARDS") == "no") return;
        var assembly = Next.Value.Compiler;
        var (compiler, chosen) = (CompilerIn(assembly), assembly.GetType("Canopy.Compiler.DeviceOfRuns")!.GetField("Device")!);
        var program = CSharpCompilation.Create(
            "Program", [CSharpSyntaxTree.ParseText(Small, Options), CSharpSyntaxTree.ParseText("global using System; global using Canopy;", Options)], Next.Value.Project.References,
            new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var (translated, expected) = Made(compiler, program, Options);
        Assert.Empty(translated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        try
        {
            // The compiler has thousands of kernels, and a card keeps what it made of them until it is closed. So each card is opened alone.
            for (var (at, cards) = (0, 1); at < cards; at++)
            {
                Devices.WithOwn(library =>
                {
                    var all = Devices.On(library).Where(d => d.Backend != Backend.Cpu).ToList();
                    cards = all.Count;
                    if (at >= cards) return;
                    chosen.SetValue(null, all[at]);
                    var (_, files) = Made(compiler, program, Options);
                    var on = $"{all[at].Backend} {all[at].Name}";
                    var difference = (string?)assembly.GetType("Canopy.Compiler.DeviceOfRuns")!.GetField("Difference")!.GetValue(null);
                    Assert.True(difference is null, $"{on}: {difference}");
                    Assert.Equal(expected.Keys, files.Keys);
                    foreach (var (name, text) in expected) Assert.True(text == files[name], $"{on}: {name} differs.");
                });
            }
        }
        finally
        {
            chosen.SetValue(null, Device.SingleCore);
        }
    }

    /// <summary>A program with a join, a total, a repeat and what is written, so that most rules of the compiler have something to do.</summary>
    const string Small = """
        [Table] public readonly partial record struct Person(int Age, int Town);
        [Table] public readonly partial record struct Knows(Ref<Person> Who, Ref<Person> Whom);
        [Fact(Combine.Any)] public readonly partial record struct Reaches(Ref<Person> From, Ref<Person> To);
        [Fact(Combine.Sum)] public readonly partial record struct Total(Ref<Person> Who, long Age);
        [Fact(Combine.Any)] public readonly partial record struct Neighbours(Ref<Person> One, Ref<Person> Other);
        [Repeat(BoundedBy = "pairs of people")] static class Reaching
        {
            [Rule] static Facts<Reaches> Direct(Table<Knows> all) => from k in all select new Reaches(k.Who, k.Whom);
            [Rule] static Facts<Reaches> Further(Table<Reaches> all, Table<Knows> knows) => from r in all join k in knows on r.To equals k.Who select new Reaches(r.From, k.Whom);
        }
        static class Rules
        {
            [Rule] static Facts<Neighbours> Near(Table<Person> all) => from a in all.Rows join b in all.Rows on a.Town equals b.Town where a.Age < b.Age select new Neighbours(a, b);
            [Rule] static Facts<Total> Ages(Table<Reaches> all) => from r in all select new Total(r.From, r.To.Age);
        }
        [Stage(Reads = [typeof(Person), typeof(Knows)], Rules = [typeof(Reaching), typeof(Rules)])] public static class S;
        [Pipeline(Inputs = [typeof(Person), typeof(Knows)], Stages = [typeof(S)], Outputs = [typeof(Reaches), typeof(Total), typeof(Neighbours)])] public static partial class People;
        """;
}
