using Il2Native.Compiler;

internal static class FreezeChecks
{
    internal static void Run()
    {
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
}
