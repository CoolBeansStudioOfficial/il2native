using Il2Native.Compiler;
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
            linked ? "input+graph,catalog -> diagnosticOrigins" :
                "input+graph,methods,signatures -> diagnosticOrigins",
            linked ? "graph,moduleOrder,closure -> semanticIds,frozen" : "graph,closure -> semanticIds,frozen",
            "graph,frozen -> live",
            "graph,frozen,live,semanticIds -> solution",
            "exports,graph,frozen,solution,semanticIds -> jobs",
            "graph,frozen,live,solution,semanticIds,jobs -> registers",
            "graph,frozen,solution,semanticIds,jobs+update:registers -> registers,lowered",
            "registers,exports,lowered -> modules,encoded",
            "encoded+update:modules -> modules,publication",
            linked ? "moduleOrder,frozen,publication+update:diagnosticOrigins -> diagnosticOrigins,marks" :
                "frozen,publication+update:diagnosticOrigins -> diagnosticOrigins,marks"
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

    internal static void VerifyBackendPolicyIsolation(RowProgram baseline, RowProgram alternative)
    {
        Verify(alternative);
        var encoded = baseline.Slots.Single(slot => slot.Name == "encoded").Id;
        int encode = Array.FindIndex(baseline.Dispatches, d => d.Buffers[^1] == encoded);
        if (encode <= 0 || !baseline.Slots.SequenceEqual(alternative.Slots))
            throw new Exception("The end-to-end target fixtures must share the same row layout");
        for (int i = 0; i < encode; i++)
        {
            var a = baseline.Dispatches[i];
            var b = alternative.Dispatches[i];
            var left = baseline.Kernels[a.Kernel];
            var right = alternative.Kernels[b.Kernel];
            if (a.Update != b.Update || !a.Buffers.SequenceEqual(b.Buffers) ||
                left.UsesArena != right.UsesArena || left.Parts != right.Parts || left.Team != right.Team ||
                !left.InputWidths.SequenceEqual(right.InputWidths) || !left.OutputWidths.SequenceEqual(right.OutputWidths) ||
                left.Code != right.Code)
                throw new Exception($"WASM layout options reached compiler pass {i} before encoding");
        }
        if (baseline.Kernels[baseline.Dispatches[encode].Kernel].Code ==
            alternative.Kernels[alternative.Dispatches[encode].Kernel].Code)
            throw new Exception("The WASM-only options were not observed at encoding");
    }

    internal static void VerifyAttemptIsolation()
    {
        byte[] input = EntryImages.Build(42, false);
        var calls = new[]
        {
            PeBatch.Pack([input], target: new WasmTarget().Bind()),
            PeBatch.Pack([input], target: new WasmTarget(AddressWidth.Bits64, InitialPages: 2).Bind()),
            PeBatch.Pack([[0]], target: new WasmTarget().Bind()),
            PeBatch.Pack([input], target: new WasmTarget().Bind(), outputBytes: 16)
        };
        static (uint Status, byte[] Output) Run(PeBatch batch)
        {
            var result = batch.ExecuteScalar();
            return (result.Publication[0], result.Publication[0] == 0 ? result.Artifact(0) : []);
        }

        var before = calls.Select(Run).ToArray();
        if (before[0].Status != 0 || before[1].Status != 0 || before[2].Status == 0 ||
            before[3].Status != ResidentWasm.OutputFull || before[0].Output.SequenceEqual(before[1].Output))
            throw new Exception("Attempt isolation fixtures did not cover distinct successes and failures");

        // Feed the same immutable batches through overlapping builds and
        // alternate failure order. A rejected attempt must not leak semantic
        // flags, a partially produced module, or a reused cursor.
        Parallel.For(0, 8, lane =>
        {
            for (int i = 0; i < calls.Length; i++)
            {
                int index = (lane + (lane % 2 == 0 ? i : calls.Length - i)) % calls.Length;
                var current = Run(calls[index]);
                if (current.Status != before[index].Status || !current.Output.SequenceEqual(before[index].Output))
                    throw new Exception("Concurrent compilation attempts changed one another");
            }
        });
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
        catch (InvalidOperationException e) when (e.Message.Contains("expected", StringComparison.Ordinal))
        {
            var kernels = (RowShader[])program.Kernels.Clone();
            int final = program.Dispatches[^1].Kernel;
            kernels[final] = kernels[final] with { UsesArena = true };
            try { Verify(program with { Kernels = kernels }); }
            catch (InvalidOperationException reopened) when (reopened.Message.Contains("expected", StringComparison.Ordinal)) { return; }
            throw new Exception("The pass proof accepted reopening the images during publication");
        }
        throw new Exception("The pass proof accepted a plan with no solution dependency");
    }
}
