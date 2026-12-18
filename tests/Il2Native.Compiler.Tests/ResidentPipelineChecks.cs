using Il2Native.Compiler.Resident;

// Check the real map definition used by the scalar and device executors, not
// a second implementation of it. This is intentionally exact: a newly read
// row, reordered map, or reused slot needs an explicit contract change.
internal static class ResidentPipelineChecks
{
    internal static void Verify(RowProgram program)
    {
        bool linked = program.Slots.Any(slot => slot.Name == "catalog");
        string[] front = [
            ..(linked ? new[] { "input+ -> catalog", "input+catalog -> moduleOrder" } : []),
            "input+ -> headers",
            "input+headers -> signatures,methods",
            "input+methods,signatures -> exports",
            "input+headers,methods -> raw",
            linked ? "input+signatures,catalog,raw,exports -> graph,bodies,ssa" :
                "input+signatures,methods,raw,exports -> graph,bodies,ssa",
            linked ? "input+graph,catalog -> methodDependencies" :
                "input+graph,methods,signatures -> methodDependencies",
            "methodDependencies -> dependencies",
            "input+methods,dependencies -> initializer",
            "input+headers,initializer -> moduleBodies",
            "input+methods,dependencies -> initializer",
            "input+headers,initializer -> ownerBodies"
        ];
        string[] tail = [
            "signatures,bodies,ssa,dependencies,moduleBodies,ownerBodies -> closure",
            linked ? "graph,moduleOrder,closure -> semanticIds,frozen" : "graph,closure -> semanticIds,frozen",
            linked ? "input+graph,frozen,catalog,catalog -> diagnosticOrigins" :
                "input+graph,frozen,methods,signatures -> diagnosticOrigins",
            "graph,frozen -> live",
            "graph,frozen,live,semanticIds -> solution",
            "exports,graph,frozen,solution,semanticIds -> jobs",
            "graph,frozen,live,solution,semanticIds,jobs -> registers",
            "graph,frozen,solution,semanticIds,jobs+update:registers -> registers,lowered",
            "registers,exports,lowered -> modules,encoded",
            "encoded+update:modules -> modules,publication",
            "publication -> marks"
        ];
        var expected = front.Concat(tail).ToArray();
        var seen = new HashSet<int>();
        if (program.Dispatches.Length != expected.Length)
            throw new InvalidOperationException("Unexpected number of resident passes");
        for (int i = 0; i < expected.Length; i++)
        {
            var dispatch = program.Dispatches[i];
            var kernel = program.Kernels[dispatch.Kernel];
            var inputs = dispatch.Buffers.Take(kernel.InputWidths.Length).ToArray();
            var outputs = dispatch.Buffers.Skip(kernel.InputWidths.Length).ToArray();
            if (inputs.Any(id => !seen.Contains(id)) || outputs.Any(inputs.Contains))
                throw new InvalidOperationException($"Resident pass {i} reads an unpublished or aliased row");
            if (dispatch.Update != -1 && (!seen.Contains(dispatch.Update) || outputs.FirstOrDefault(-1) != dispatch.Update))
                throw new InvalidOperationException($"Resident pass {i} updates an unpublished row");
            var update = dispatch.Update == -1 ? "" : "+update:" + program.Slots[dispatch.Update].Name;
            var actual = (kernel.UsesArena ? "input+" : "") +
                string.Join(',', inputs.Select(id => program.Slots[id].Name)) + update + " -> " +
                string.Join(',', outputs.Select(id => program.Slots[id].Name));
            if (actual != expected[i])
                throw new InvalidOperationException($"Resident pass {i}: expected {expected[i]}; found {actual}");
            seen.UnionWith(outputs);
        }
    }

    internal static void RejectHiddenPlannerInput(RowProgram program)
    {
        int Slot(string name) => program.Slots.Single(slot => slot.Name == name).Id;
        int planner = Array.FindIndex(program.Dispatches, d => d.Buffers[^1] == Slot("jobs"));
        int graph = Slot("graph"), solution = Slot("solution");
        var dispatches = (RowDispatch[])program.Dispatches.Clone();
        var p = dispatches[planner];
        dispatches[planner] = p with { Buffers = p.Buffers.Select(id => id == solution ? graph : id).ToArray() };
        try { Verify(program with { Dispatches = dispatches }); }
        catch (InvalidOperationException e) when (e.Message.Contains("expected", StringComparison.Ordinal)) { return; }
        throw new Exception("The pass proof accepted a plan with no solution dependency");
    }
}
