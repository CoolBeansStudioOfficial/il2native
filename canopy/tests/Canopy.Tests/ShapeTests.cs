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
    static readonly string[] Bookkeeping = ["Unsupported", "Break", "Carry", "Cover", "Either", "MustEqual", "Quotient", "Tally"];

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
}
