using Il2Native.Compiler.Resident;

internal static class ClosureChecks
{
    private const uint Invalid = uint.MaxValue;

    internal static void Run()
    {
        uint[] signature = [1, 0x10, 0, 0x06000001];
        uint[] body = [0, 100, 101, 3, 8, 0, 1, 42];
        uint[] ssa = [0, 1, 1, 42, 0, 2, 0, 2];
        uint[] dependencies = [0, 0, 0, 0x02000001];
        uint[] output = new uint[8];

        EntryClosure.Verify(signature, body, ssa, dependencies, output);
        Check(output.SequenceEqual(new uint[] { 0, 1, signature[3], dependencies[3], 1, 42, 0, 2 }),
            "valid constant-return closure");

        foreach (int word in Enumerable.Range(1, 7))
        {
            uint[] mutated = (uint[])ssa.Clone();
            mutated[word] ^= 1;
            Array.Fill(output, 0xfeedu);
            EntryClosure.Verify(signature, body, mutated, dependencies, output);
            Check(output[0] == Invalid && output.Skip(1).All(value => value == 0),
                $"invalid SSA word {word}");
        }

        foreach (uint owner in new uint[] { 0, 0x06000001, 0x02000000 })
        {
            uint[] invalidOwner = (uint[])dependencies.Clone();
            invalidOwner[3] = owner;
            EntryClosure.Verify(signature, body, ssa, invalidOwner, output);
            Check(output[0] == Invalid && output.Skip(1).All(value => value == 0), "invalid owner token");
        }

        uint[] upstream = (uint[])ssa.Clone();
        upstream[0] = 7;
        EntryClosure.Verify(signature, body, upstream, dependencies, output);
        Check(output[0] == 7 && output.Skip(1).All(value => value == 0), "upstream SSA error propagation");

        uint[] dependencyError = [10, 0, 0, 0];
        EntryClosure.Verify(signature, body, ssa, dependencyError, output);
        Check(output[0] == 10 && output.Skip(1).All(value => value == 0), "upstream dependency error propagation");

        foreach (var cctor in new[]
        {
            new uint[] { 0, 0x06000002, 0, dependencies[3] },
            new uint[] { 0, 0, 0x06000003, dependencies[3] },
            new uint[] { 0, 0x06000002, 0x06000003, dependencies[3] }
        })
        {
            EntryClosure.Verify(signature, body, ssa, cctor, output);
            Check(output[0] == 11 && output.Skip(1).All(value => value == 0), "cctor rejection status");
        }

        uint[] bodyError = (uint[])body.Clone();
        bodyError[0] = 7;
        uint[] bodyErrorSsa = (uint[])ssa.Clone();
        bodyErrorSsa[0] = 7;
        EntryClosure.Verify(signature, bodyError, bodyErrorSsa, dependencies, output);
        Check(output[0] == 7 && output.Skip(1).All(value => value == 0), "upstream body error propagation");

        CheckThrows(() => EntryClosure.Verify([], body, ssa, dependencies, output), "signature length");
        CheckThrows(() => EntryClosure.Verify(signature, [], ssa, dependencies, output), "body length");
        CheckThrows(() => EntryClosure.Verify(signature, body, [], dependencies, output), "SSA length");
        CheckThrows(() => EntryClosure.Verify(signature, body, ssa, [], output), "dependency length");
        CheckThrows(() => EntryClosure.Verify(signature, body, ssa, dependencies, new uint[7]), "output length");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception($"Entry closure check failed: {name}");
    }

    private static void CheckThrows(Action action, string name)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new Exception($"Entry closure accepted invalid {name}");
    }
}
