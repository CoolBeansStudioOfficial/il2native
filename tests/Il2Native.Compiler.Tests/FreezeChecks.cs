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
