#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

/// <summary>The split check (docs/design/SHIFT-5.md 3.4): do the type system's types and the compile's working types sit in
/// different cycle-capable components? Only then can the working objects be freed as a group of their own when the compiler
/// lets them go. IL2WASM_GROUPS_SPLIT=1 reports; =strict also exits 3 when the sides share a component.
/// IL2WASM_GROUPS_SPLIT_SIDES="A names;B names" (names a type's stable key contains, comma-separated) overrides the sides.
/// Reads only GroupFacts and the solution, so it costs nothing when the switch is off.</summary>
public static class GroupSplit
{
    static readonly string? s_mode = Environment.GetEnvironmentVariable("IL2WASM_GROUPS_SPLIT") is { Length: > 0 } m ? m : null;
    const string DefaultSides =
        "]Internal.TypeSystem.Ecma.EcmaModule,]Internal.TypeSystem.Ecma.EcmaType,]Internal.TypeSystem.Ecma.EcmaMethod,]Internal.TypeSystem.Ecma.EcmaField,"
        + "]Il2Wasm.IL.Types.IlContext,]System.Reflection.Metadata.MetadataReader,]System.Reflection.PortableExecutable.PEReader"
        + ";]Il2Wasm.IL.Ir.Body,]Il2Wasm.IL.Ir.Node,]Il2Wasm.IL.Lower.IlCompiler,]Il2Wasm.IL.Lower.FunctionLowering,]Il2Wasm.IL.Memory.Analyzer,]Il2Wasm.IL.Memory.ProgramSolution";

    /// <summary>Called once after the components (Groups.cs, hook D). A no-op unless IL2WASM_GROUPS_SPLIT is set.</summary>
    public static void Check(ProgramSolution s, GroupFacts g)
    {
        if (s_mode == null) return;
        string spec = Environment.GetEnvironmentVariable("IL2WASM_GROUPS_SPLIT_SIDES") is { Length: > 0 } e ? e : DefaultSides;
        var parts = spec.Split(';');
        if (parts.Length != 2) { Console.Error.WriteLine("groups-split: IL2WASM_GROUPS_SPLIT_SIDES needs two sides separated by ';'"); return; }
        var types = g.CycleTypes.Concat(g.SccByType.Keys).Distinct().ToList();   // (a type in neither is acyclic: it shares no component)
        List<TypeDesc> Side(string names)
        {
            var ns = names.Split(',', StringSplitOptions.RemoveEmptyEntries);
            return types.Where(t => { var k = StableKey.Of(t); return ns.Any(x => k.Contains(x, StringComparison.Ordinal)); }).OrderBy(StableKey.Of, StringComparer.Ordinal).ToList();
        }
        var a = Side(parts[0]); var b = Side(parts[1]);
        var compsA = a.GroupBy(g.SccOf).ToDictionary(x => x.Key, x => x.ToList());
        var compsB = b.GroupBy(g.SccOf).ToDictionary(x => x.Key, x => x.ToList());
        var shared = compsA.Keys.Where(c => c > 0 && compsB.ContainsKey(c)).OrderBy(c => c).ToList();
        var sb = new StringBuilder();
        string Comps(Dictionary<int, List<TypeDesc>> cs) => string.Join(", ", cs.OrderBy(x => x.Key).Select(x => (x.Key == 0 ? "acyclic" : "#" + x.Key) + " (" + x.Value.Count + ")"));
        if (shared.Count == 0)
            sb.Append($"groups-split: ok: side A ({a.Count} types) in {Comps(compsA)}; side B ({b.Count} types) in {Comps(compsB)}\n");
        else
        {
            int size = g.CycleTypes.Count(t => shared.Contains(g.SccOf(t)));
            sb.Append($"groups-split: FAIL: {shared.Count} component(s) hold both sides ({size} types): side A {Comps(compsA)}; side B {Comps(compsB)}\n");
            foreach (int c in shared)
                sb.Append($"  #{c}: A {string.Join(", ", compsA[c].Take(8).Select(StableKey.Of))}; B {string.Join(", ", compsB[c].Take(8).Select(StableKey.Of))}\n");
        }
        Console.Error.Write(sb.ToString());
        if (shared.Count > 0 && s_mode == "strict") Environment.Exit(3);
    }
}
