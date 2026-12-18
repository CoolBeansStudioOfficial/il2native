#nullable enable

namespace Il2Native.IL.Ir;

// il-runtime: .NET's two-pass exception handling runs a filter before the finally blocks of the frames it would
// unwind (SPEC 3), so a filter is compiled as a function of its own that the first pass calls (Lower/Filters.cs),
// while the method's frame is still there. Every local and argument the filter uses is therefore a frame variable
// (InFrame): the method and its filter read and write the same memory. An argument that is a struct lives in the
// caller's copy, which the filter's function cannot reach: such a method keeps its filters in one pass.
public sealed partial class Importer
{
    void FilterSlots()
    {
        if (!_source.HasFilters) return;
        foreach (var use in _source.VariableUses)
        {
            bool inFilter = false;
            for (var r = Innermost(use.Offset); r != null; r = r.Parent) if (r.Kind == RegionKind.Filter) { inFilter = true; break; }
            if (!inFilter) continue;
            int v = use.Index + (use.IsLocal ? _nArgs : 0);
            if (!_slotOf.TryGetValue(v, out int si)) { _slotOf[v] = si = _body.Vars.Count; _body.Vars.Add(new Var { Kind = Kinds.Of(VarType(v)), Type = VarType(v) }); }
            if (_body.Vars[si].ArgIndex >= 0) { _body.FiltersOnePass = true; continue; }
            _body.Vars[si].InFrame = true;
        }
    }
}
