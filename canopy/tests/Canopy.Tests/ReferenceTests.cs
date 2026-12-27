using System.Reflection;
using System.Reflection.Emit;
using Canopy;

namespace CanopyTests;

/// <summary>Section 5.1: a back end needs nothing but "apply to every row", "total" and "running total" to run everything correctly.</summary>
public class ReferenceTests
{
    /// <summary>
    /// What the reference takes from the CPU's back end: what kernels are written against, and the host's part of a run. It has no
    /// command of the CPU's.
    /// </summary>
    static readonly HashSet<string> Runtime =
    [
        "CpuColumns", "CpuRows", "CpuBytes", "CpuSpread", "CpuKernel", "KeyIndex", "GrownTable", "Workers", "Arrays", "RunStopped",
        "BestFirst.PlaceOf",
        "CpuRun..ctor", "CpuRun.get_Program", "CpuRun.get_Schedule", "CpuRun.get_Columns", "CpuRun.get_Counts", "CpuRun.Charge", "CpuRun.Release",
        "CpuRun.Rows", "CpuRun.New", "CpuRun.NewNarrow", "CpuRun.NewWide", "CpuRun.NewCleared", "CpuRun.Kinds", "CpuRun.SizeOf",

        // The inputs, and commands one after another. A command by itself is not among them.
        "CpuRun.Execute(InputColumns)", "CpuRun.Execute(IReadOnlyList`1,Liveness,CpuRound)",
    ];

    [Fact]
    public void The_reference_has_no_command_of_the_processors()
    {
        var found = new SortedSet<string>();
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var type in typeof(Device).Assembly.GetTypes().Where(t => t.Namespace == "Canopy.Reference"))
        foreach (var method in type.GetMethods(all).Concat<MethodBase>(type.GetConstructors(all)))
        foreach (var called in Calls(method))
        {
            var of = called.DeclaringType!;
            while (of.DeclaringType is { } outer) of = outer;
            var name = of.Name.Split('`')[0];
            if (of.Namespace != "Canopy.Cpu" || Runtime.Contains(name)) continue;
            var parameters = called.Name == "Execute" ? "(" + string.Join(",", called.GetParameters().Select(p => p.ParameterType.Name)) + ")" : "";
            if (!Runtime.Contains($"{name}.{called.Name}{parameters}")) found.Add($"{type.Name}.{method.Name} calls {name}.{called.Name}{parameters}");
        }

        Assert.True(found.Count == 0, string.Join("\n", found));
    }

    static readonly Dictionary<short, OpCode> Codes =
        typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (OpCode)f.GetValue(null)!).ToDictionary(c => c.Value);

    /// <summary>The methods that a method's code names.</summary>
    internal static IEnumerable<MethodBase> Calls(MethodBase method)
    {
        if (method.GetMethodBody()?.GetILAsByteArray() is not { } code) yield break;
        for (var at = 0; at < code.Length;)
        {
            var value = code[at] == 0xFE ? (short)(0xFE00 | code[at + 1]) : code[at];
            var operation = Codes[value];
            at += operation.Size;
            if (operation.OperandType == OperandType.InlineMethod)
                yield return method.Module.ResolveMethod(BitConverter.ToInt32(code, at), method.DeclaringType!.GetGenericArguments(), method is MethodInfo { IsGenericMethod: true } ? method.GetGenericArguments() : null)!;
            at += operation.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(code, at),
                _ => 4,
            };
        }
    }
}
