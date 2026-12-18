using Il2Native.Compiler.Tests.ScalarBaseline;

internal static class FreezeChecks
{
    internal static void Run()
    {
        CheckWriteClosure();
        Definition a = new(1, 1), b = new(0, 1);
        Export root = new("root", a);
        Template Call(Definition caller, Definition callee) =>
            new(caller, new(Scalar.I32, []), [new(Op.Call, 17, 0, 0, Callee: callee)], [],
                [new(0, 0, 0, 1, 0, -1, -1, 0, 0)]);

        // A recursive pair discovered in reverse canonical order, with two aliases of one root.
        var seen = new HashSet<Definition>();
        var frozen = Scan.From([root, new("alias", a)], id =>
        {
            if (!seen.Add(id)) throw new Exception("Duplicate import");
            return Call(id, id == a ? b : a);
        });
        if (seen.Count != 2 || frozen.MethodIds[a] != 1 || frozen.MethodIds[b] != 0)
            throw new Exception("Incorrect frozen identities");
        if (Solution.Solve(frozen).CanDiscardCall.Any(value => value))
            throw new Exception("Mutual recursion incorrectly proved terminating");

        StaticField changed = new(new(1, 1), Scalar.I32);
        StaticField stable = new(new(2, 1), Scalar.I32);
        var writer = Call(b, a) with
        {
            Operations = [new(Op.Constant, 0, Constant: 7),
                new(Op.StoreStatic, 1, 0, Type: Scalar.Void, Field: changed),
                new(Op.Call, 2, 0, 0, Callee: a)],
            Blocks = [new(0, 0, 0, 3, 2, -1, -1, 0, 0)]
        };
        Definition outer = new(3, 1);
        var observer = Call(outer, a) with
        {
            Operations = [new(Op.LoadStatic, 0, Field: stable), new(Op.LoadStatic, 1, Field: changed),
                new(Op.Call, 2, 0, 0, Callee: a), new(Op.LoadStatic, 3, Field: stable),
                new(Op.LoadStatic, 4, Field: changed), new(Op.Add, 5, 3, 4)],
            Blocks = [new(0, 0, 0, 6, 5, -1, -1, 0, 0)]
        };
        var recursive = Solution.Solve(FrozenProgram.Create([new("outer", outer)], [observer, Call(a, b), writer]));
        foreach (var summary in recursive.StaticWrites)
            if (!summary.SequenceEqual([changed.Id])) throw new Exception("Incorrect recursive write set");
        var reuse = EmissionPlan.Create(recursive).Jobs.Single(job => job.Body.Id == outer);
        if (reuse.Source(3) != 0 || reuse.Source(4) != 4 || !reuse.Live[0] || reuse.Live[1] ||
            !reuse.Live[2] || reuse.Live[3] || !reuse.Live[4])
            throw new Exception("Invalid load forwarding across recursion");

        Definition c = new(2, 1);
        Template leaf = new(c, new(Scalar.I32, []), [new(Op.Constant, 0, Constant: 7)], [],
            [new(0, 0, 0, 1, 0, -1, -1, 0, 0)]);
        Template ignore = new(a, new(Scalar.I32, []),
            [new(Op.Call, 4, 0, 0, Callee: b), new(Op.Constant, 9, Constant: 42)], [],
            [new(0, 0, 0, 2, 1, -1, -1, 0, 0)]);
        var chain = FrozenProgram.Create([root], [ignore, Call(b, c), leaf]);
        var solution = Solution.Solve(chain);
        var plan = EmissionPlan.Create(solution);
        if (!solution.CanDiscardCall.All(value => value) || plan.Jobs.Length != 1 ||
            plan.Jobs[0].Reason.Export != root.Name || plan.Jobs[0].Live[0] || !plan.Jobs[0].Live[1])
            throw new Exception("Dead call chain still demanded");

        // The same chain now ends in a self-loop. The outer call must execute even though
        // its result is dropped. Never run this test program in the host or in WASM.
        var loop = leaf with { Operations = [], Blocks = [new(0, 0, 0, 0, -1, 0, -1, 0, 0)] };
        var looping = Solution.Solve(FrozenProgram.Create([root], [loop, Call(b, c), ignore]));
        var retained = EmissionPlan.Create(looping);
        if (looping.CanDiscardCall.Any(value => value) || retained.Jobs.Length != 3 ||
            !retained.Jobs[1].Live[0] || retained.Jobs[0].Reason != new DemandReason(null, a, 4))
            throw new Exception("Dropped a possibly diverging call or lost its origin");

        var exported = FrozenProgram.Create([root, new("also", b)], [ignore, Call(b, c), leaf]);
        var independent = EmissionPlan.Create(Solution.Solve(exported));
        if (independent.Jobs.Length != 3 || independent.Jobs[1].Live[0] ||
            independent.Jobs[0].Reason.Export != "also")
            throw new Exception("Independent export demand lost or dead call retained");

        void Reject(Template body, string reason)
        {
            try { FrozenProgram.Create([root], [body]); }
            catch (InvalidOperationException e) when (e.Message.Contains(reason, StringComparison.Ordinal)) { return; }
            throw new Exception($"Invalid template accepted: {reason}");
        }
        Reject(Call(a, b), "IL_0011: Direct call has no declared body");
        Reject(Call(a, a) with { Operations = [new(Op.Add, 0, 0, 0)] }, "Unavailable SSA value");
        Reject(new(a, new(Scalar.I64, []),
            [new(Op.Constant, 0), new(Op.Parameter, 1, Type: Scalar.I64)], [0],
            [new(0, 0, 0, 1, -1, 1, -1, 0, 0), new(1, 1, 1, 2, 1, -1, -1, 1, 0)]),
            "Type mismatch on edge");
    }

    // Each method writes its own unique key. Compare the component solver with direct
    // graph reachability, including self-edges, mutual recursion and disconnected components.
    private static void CheckWriteClosure()
    {
        const int count = 3;
        for (int mask = 0; mask < 1 << (count * count); mask++)
        {
            var bodies = new List<Template>();
            var roots = new List<Export>();
            var reaches = new bool[count, count];
            for (int i = 0; i < count; i++)
            {
                Definition id = new(0, i + 1);
                roots.Add(new($"m{i}", id));
                var ops = new List<Operation>
                {
                    new(Op.Constant, 0),
                    new(Op.StoreStatic, 1, 0, Type: Scalar.Void, Field: new(new(0, i + 1), Scalar.I32))
                };
                reaches[i, i] = true;
                for (int j = 0; j < count; j++)
                {
                    if ((mask & (1 << (i * count + j))) == 0) continue;
                    reaches[i, j] = true;
                    ops.Add(new(Op.Call, ops.Count, 0, 0, Callee: new(0, j + 1)));
                }
                bodies.Add(new(id, new(Scalar.I32, []), [.. ops], [],
                    [new(0, 0, 0, ops.Count, 0, -1, -1, 0, 0)]));
            }
            for (int k = 0; k < count; k++)
            for (int i = 0; i < count; i++)
            for (int j = 0; j < count; j++)
                reaches[i, j] |= reaches[i, k] && reaches[k, j];

            var solution = Solution.Solve(FrozenProgram.Create([.. roots], bodies));
            for (int i = 0; i < count; i++)
            {
                var expected = Enumerable.Range(0, count).Where(j => reaches[i, j]).Select(j => new FieldId(0, j + 1));
                if (!solution.StaticWrites[i].SequenceEqual(expected))
                    throw new Exception($"Wrong write set for graph {mask}, method {i}");
            }
        }
    }
}
