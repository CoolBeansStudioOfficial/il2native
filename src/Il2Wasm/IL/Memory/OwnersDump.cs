#nullable enable
using System;
using System.Linq;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// Shift 2's dump (docs/design/SHIFT-2.md 5.1): IL2WASM_OWNERS_DUMP=<file> writes, once the facts are solved, every key's
// uniqueness (with the first reason a Shared key is shared) and every method's summary, in a stable order, so two
// builds of one program give the same file.

public sealed partial class OwnerFacts
{
    string KeyName(int k) => k < 0 ? "*" : k < _sol.Keys.Count ? _sol.Keys[k].ToString() : "#" + k;
    internal string ProvString(Prov p) => p.IsDetached ? "detached" : string.Join(" ", (p.Unknown ? ["?"] : Array.Empty<string>())
        .Concat(p.Keys.Items.ToArray().Select(KeyName).OrderBy(x => x, StringComparer.Ordinal))
        .Concat(Enumerable.Range(0, 32).Where(i => (p.Args & (1u << i)) != 0).Select(i => "arg" + i)));
    internal string PathString(AccessPath? p) => p == null ? "-" : (p.Root switch { PathRoot.Any => "*", PathRoot.Static => "static(" + KeyName(p.Index) + ")", _ => p.Root + "(" + p.Index + ")" })
        + string.Concat(p.Steps.Select(s => (s.Elem ? "[" : ".") + KeyName(s.Key) + (s.Elem ? "]" : "")));
    internal string SlotString(SlotRef s) => PathString(s.Container) + " : " + KeyName(s.Key);

    public string Dump(MethodDesc? m = null)
    {
        EnsureSolved();
        if (_top) return "owners: top" + (Off ? " (IL2WASM_NO_OWNERS=1)" : " (the type sets are not solved)");
        var sb = new System.Text.StringBuilder();
        if (m != null) { DumpMethod(sb, m); return sb.ToString(); }
        sb.Append($"owners: {_sharedWhy.Length} keys, {_sharedWhy.Count(x => x != null)} Shared\n");
        foreach (int k in _sol.Keys.StableOrder())
        {
            if (k >= _sharedWhy.Length) continue;
            var mk = _sol.Keys[k];
            if (mk.Kind is KeyKind.Var or KeyKind.Private || CanonKey(mk) != mk) continue;   // (an instantiated field's key: its typical one answers)
            sb.Append(mk).Append(" : ").Append(_sharedWhy[k] == null ? "Unique" : "Shared (" + _sharedWhy[k] + ")").Append('\n');
        }
        foreach (int id in _sol.Methods.StableOrder(StableKey.Of)) DumpMethod(sb, _sol.Methods[id]);
        return sb.ToString();
    }

    void DumpMethod(System.Text.StringBuilder sb, MethodDesc m)
    {
        if (!_methods.TryGetValue(m, out var mo)) return;
        sb.Append(StableKey.Of(m)).Append('\n');
        sb.Append("  params: ").Append(string.Join(" | ", mo.ParamProv.Select(ProvString))).Append('\n');
        sb.Append("  result: ").Append(ProvString(mo.ResultProv)).Append(" path ").Append(PathString(mo.ResultPath)).Append(mo.ResultIsolated ? " isolated" : "").Append('\n');
        if (mo.StoredParams != 0) sb.Append("  stores params: ").Append(string.Join(" ", Enumerable.Range(0, Math.Min(32, mo.ParamKeys.Length)).Where(i => (mo.StoredParams & (1u << i)) != 0)
            .Select(i => i + ((mo.StoresUnknown & (1u << i)) != 0 ? "?" : "") + "{" + string.Join(",", mo.ParamKeys[i].Items.ToArray().Select(KeyName).OrderBy(x => x, StringComparer.Ordinal)) + "}"))).Append('\n');
        foreach (var w in mo.Writes.Select(SlotString).OrderBy(x => x, StringComparer.Ordinal)) sb.Append("  writes ").Append(w).Append('\n');
        foreach (var t in mo.Takes.Select(SlotString).OrderBy(x => x, StringComparer.Ordinal)) sb.Append("  takes ").Append(t).Append('\n');
    }

    /// <summary>The tests' question (EndToEnd's "// owners: shared|unique Name" lines): whether the key a name gives is Unique.
    /// "Type.field" names a field or a static of a type by its simple name (nested types by their own name), "Type[]" the
    /// elements of an array of that type; a type of the program module first. Null: no such key, or the facts are Top.</summary>
    public bool? UniqueByName(string name, object? programModule)
    {
        EnsureSolved();
        if (_top) return null;
        bool elem = name.EndsWith("[]", StringComparison.Ordinal);
        int dot = name.LastIndexOf('.');
        string tn = elem ? name[..^2] : dot > 0 ? name[..dot] : name, fn = elem || dot < 0 ? "" : name[(dot + 1)..];
        static bool Named(TypeDesc? t, string n) => t is MetadataType mt && mt.GetName() == n;
        static bool Mine(TypeDesc? t, object? mod) => mod != null && t?.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, mod);
        int best = -1; bool bestMine = false;
        for (int k = 0; k < _sharedWhy.Length && k < _sol.Keys.Count; k++)
        {
            var mk = _sol.Keys[k];
            if (CanonKey(mk) != mk) continue;
            TypeDesc? owner;
            if (elem) { if (mk.Kind != KeyKind.Elem || mk.Target is not TypeDesc et || !Named(et, tn)) continue; owner = et; }
            else { if (mk.Kind is not (KeyKind.Field or KeyKind.Static) || mk.Target is not FieldDesc f || f.GetName() != fn || !Named(f.OwningType, tn)) continue; owner = f.OwningType; }
            bool mine = Mine(owner, programModule);
            if (best < 0 || mine && !bestMine) { best = k; bestMine = mine; }
        }
        return best < 0 ? null : _sharedWhy[best] == null;
    }
}
