using System.Reflection;
using System.Runtime.CompilerServices;
using Canopy;
using Canopy.Compiler.Plan;
using Canopy.Parallel;

namespace CanopyTests;

/// <summary>What the specification says of how Canopy is made, where code can be asked.</summary>
public class ShapeTests
{
    /// <summary>Commands that move no rows: they change numbers of the host or of a card, or end something.</summary>
    static readonly string[] Bookkeeping = ["Unsupported", "Break", "Carry", "Either", "MustEqual", "Quotient", "Skip", "Tally"];

    /// <summary>Section 3.4: every operation has a least, a method and how good that is, on every back end.</summary>
    [Fact]
    public void Every_command_has_a_limit_or_only_keeps_books()
    {
        var types = typeof(Command).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(Command)) && !t.IsAbstract).ToList();
        Assert.True(types.Count > 40, $"{types.Count} commands were found.");
        var missing = new List<string>();
        foreach (var type in types)
        foreach (var back in Enum.GetValues<Backend>())
        {
            // A sort that is put together with what comes after it is that sort.
            var command = type.Name == nameof(Grouping) ? new Grouping(new Sort([], 0, 0), null!, []) : (Command)RuntimeHelpers.GetUninitializedObject(type);
            var limit = Limits.Of(command, back);
            if (limit is null != Bookkeeping.Contains(type.Name)) missing.Add($"{type.Name} on {back}");
        }

        Assert.True(missing.Count == 0, "Limits.Of does not say the right thing of " + string.Join(", ", missing));
    }

    /// <summary>Section 3.1: the plan says nothing about any device, so none of its parts has a place for that.</summary>
    [Fact]
    public void The_plan_has_no_place_for_anything_about_a_device()
    {
        string[] words = ["Cpu", "Gpu", "Cuda", "Ptx", "Wgsl", "Device", "Backend", "Workgroup", "Subgroup", "Warp", "Core", "Vector"];
        var found = new List<string>();
        var plan = typeof(Pipeline).Assembly.GetTypes().Where(t => t.Namespace == typeof(Pipeline).Namespace && !t.Name.StartsWith('<')).ToList();
        Assert.True(plan.Count > 40, $"{plan.Count} types were found.");
        foreach (var type in plan)
        {
            var named = type.GetProperties(BindingFlags.Instance | BindingFlags.Public).Select(p => p.Name).Append(type.Name)
                .Concat(type.IsEnum ? Enum.GetNames(type) : []);
            found.AddRange(named.Where(n => words.Any(w => n.Contains(w, StringComparison.Ordinal))).Select(n => $"{type.Name}: {n}"));
            found.AddRange(type.GetProperties().SelectMany(p => Inside(p.PropertyType))
                .Where(t => t.Assembly == type.Assembly && t.Namespace != type.Namespace).Select(t => $"{type.Name} holds {t.FullName}"));
        }

        Assert.True(found.Count == 0, string.Join("\n", found));

        static IEnumerable<Type> Inside(Type type) =>
            type.IsArray ? Inside(type.GetElementType()!) : type.IsGenericType ? type.GetGenericArguments().SelectMany(Inside) : [type];
    }

    /// <summary>
    /// Section 6: one steps through a rule in a debugger on scalar, which works because scalar calls the method that was written, not
    /// something made from it.
    /// </summary>
    [Fact]
    public void Scalar_calls_the_rules_as_they_were_written()
    {
        const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var assembly = typeof(Canopy.Examples.Specification).Assembly;
        var rules = assembly.GetTypes().SelectMany(t => t.GetMethods(all)).Where(m => m.GetCustomAttribute<RuleAttribute>() is not null).ToList();
        var called = assembly.GetTypes().Where(t => t.Namespace == "Canopy.Generated").SelectMany(t => t.GetMethods(all))
            .Select(m => m.GetCustomAttribute<UnsafeAccessorAttribute>() is { } accessor ? (accessor.Name, Holder: m.GetParameters()[0].GetCustomAttribute<UnsafeAccessorTypeAttribute>()?.TypeName) : default)
            .Where(a => a.Name is not null).ToList();
        var missing = rules.Where(r => !called.Any(a => a.Name == r.Name && a.Holder?.Split(',')[0] == r.DeclaringType!.FullName)).Select(r => $"{r.DeclaringType!.Name}.{r.Name}");
        Assert.True(rules.Count > 20 && !missing.Any(), $"{rules.Count} rules. Scalar calls no method of " + string.Join(", ", missing));
    }

    /// <summary>
    /// Sections 2.4 and 5.3: a rule whose conversions a browser makes otherwise, in itself or in a row function, has a copy that makes
    /// them as .NET does. BrowserTests compares what the copies give.
    /// </summary>
    [Fact]
    public void Rules_that_convert_have_copies_for_browsers()
    {
        const BindingFlags all = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var copies = typeof(Canopy.Examples.Specification).Assembly.GetTypes().Where(t => t.Namespace?.EndsWith("CanopyExactly", StringComparison.Ordinal) == true)
            .SelectMany(t => t.GetMethods(all)).Select(m => m.Name).ToHashSet();
        foreach (var name in (string[])["ConvertExactly", "OnFloatsExactly", "OnDoubles", "Single"])
            Assert.Equal(name != "OnDoubles", copies.Contains(name));
    }

    /// <summary>A copy takes along the types that only the class of the rule sees, with what they convert.</summary>
    [Fact]
    public void A_copy_takes_along_private_types()
    {
        var (built, errors) = Build.Compile("""
            [Table] public readonly partial record struct N(double D);
            [Fact(Combine.Only)] public readonly partial record struct Small(Ref<N> N, int Value);
            [Stage(Reads = [typeof(N)])] public static class Smalls
            {
                enum Sign : byte { Below, Above }
                readonly record struct Parts(Sign Sign, double Size)
                {
                    public const int Base = 10;
                    public static int Whole(Parts parts) => (int)parts.Size + Base;
                    public static Parts Of(double value) => new(value < 0 ? Sign.Below : Sign.Above, value);
                }
                static int Read(Parts parts) => parts.Sign == Sign.Below ? -Parts.Whole(parts) : Parts.Whole(parts) + Parts.Base;
                [Rule] static Facts<Small> Of(Table<N> ns) => from n in ns.Rows select new Small(n, Read(Parts.Of(n.D)) + (int)n.D);
            }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(Smalls)], Outputs = [typeof(Small)])] public static partial class P;
            """, "Hidden");
        Assert.Empty(errors);
        Assert.NotEmpty(Build.Emit(built));
    }

    /// <summary>A library's row functions have their copies in the library, and the copies of a project that builds on it call them.</summary>
    [Fact]
    public void A_copy_calls_the_copies_of_a_library()
    {
        var (library, errors) = Build.Compile("""
            [Table] public readonly partial record struct N(double D);
            [Fact(Combine.Only)] public readonly partial record struct Small(Ref<N> N, int Value);
            [Stage(Reads = [typeof(N)])] public static class Smalls
            {
                public static int Whole(double value) => (int)value;
                [Rule] static Facts<Small> Of(Table<N> ns) => from n in ns.Rows select new Small(n, Whole(n.D));
            }
            """, "Shared");
        Assert.Empty(errors);
        var image = Build.Emit(library);
        var (consumer, problems) = Build.Compile("""
            [Fact(Combine.Only)] public readonly partial record struct Twice(Ref<N> N, int Value);
            [Stage(Reads = [typeof(N)])] public static class Doubled
            {
                [Rule] static Facts<Twice> Of(Table<N> ns) => from n in ns.Rows select new Twice(n, 2 * Smalls.Whole(n.D));
            }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(Doubled)], Outputs = [typeof(Twice)])] public static partial class P;
            """, "Consumer", Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(image));
        Assert.Empty(problems);

        var context = new System.Runtime.Loader.AssemblyLoadContext("copies", isCollectible: true);
        var shared = context.LoadFromStream(new MemoryStream(image));
        context.Resolving += (_, name) => name.Name == "Shared" ? shared : null;
        var built = context.LoadFromStream(new MemoryStream(Build.Emit(consumer)));
        var copy = built.GetType("CanopyExactly.Doubled")!.GetMethod("OfExactly", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

        // The query of the rule is in a method that the C# compiler made for its lambda.
        var called = copy.DeclaringType!.GetNestedTypes(BindingFlags.NonPublic).Prepend(copy.DeclaringType)
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .SelectMany(ReferenceTests.Calls).Where(m => m.Name == "Whole").Select(m => m.DeclaringType!.FullName).Distinct();
        Assert.Equal(["CanopyExactly.Smalls"], called);
        context.Unload();
    }
}
