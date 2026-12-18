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
        uint[] absent = new uint[8];
        uint[] initializer = [0, 100, 101, 1, 8, 0, 0, 0];
        uint[] output = new uint[8];

        EntryClosure.Define<uint, ScalarWords>(default, signature, body, ssa, dependencies, absent, absent, output);
        Check(output.SequenceEqual(new uint[] { 0, 1, signature[3], dependencies[3], 1, 42, 0, 2 }),
            "valid constant-return closure");

        foreach (int word in Enumerable.Range(1, 7))
        {
            uint[] mutated = (uint[])ssa.Clone();
            mutated[word] ^= 1;
            Array.Fill(output, 0xfeedu);
            EntryClosure.Define<uint, ScalarWords>(default, signature, body, mutated, dependencies, absent, absent, output);
            Check(output[0] == Invalid && output.Skip(1).All(value => value == 0),
                $"invalid SSA word {word}");
        }

        foreach (uint owner in new uint[] { 0, 0x06000001, 0x02000000 })
        {
            uint[] invalidOwner = (uint[])dependencies.Clone();
            invalidOwner[3] = owner;
            EntryClosure.Define<uint, ScalarWords>(default, signature, body, ssa, invalidOwner, absent, absent, output);
            Check(output[0] == Invalid && output.Skip(1).All(value => value == 0), "invalid owner token");
        }

        uint[] upstream = (uint[])ssa.Clone();
        upstream[0] = 7;
        EntryClosure.Define<uint, ScalarWords>(default, signature, body, upstream, dependencies, absent, absent, output);
        Check(output[0] == 7 && output.Skip(1).All(value => value == 0), "upstream SSA error propagation");

        uint[] dependencyError = [10, 0, 0, 0];
        EntryClosure.Define<uint, ScalarWords>(default, signature, body, ssa, dependencyError, absent, absent, output);
        Check(output[0] == 10 && output.Skip(1).All(value => value == 0), "upstream dependency error propagation");

        foreach (var cctor in new[]
        {
            new uint[] { 0, 0x06000002, 0, dependencies[3] },
            new uint[] { 0, 0, 0x06000003, dependencies[3] },
            new uint[] { 0, 0x06000002, 0x06000003, dependencies[3] }
        })
        {
            EntryClosure.Define<uint, ScalarWords>(default, signature, body, ssa, cctor, absent, absent, output);
            Check(output[0] == Invalid, "missing initializer body");
            EntryClosure.Define<uint, ScalarWords>(default, signature, body, ssa, cctor,
                cctor[1] == 0 ? absent : initializer, cctor[2] == 0 ? absent : initializer, output);
            Check(output[0] == 11 && output.Skip(1).All(value => value == 0), "cctor rejection status");
        }

        uint[] bodyError = (uint[])body.Clone();
        bodyError[0] = 7;
        uint[] bodyErrorSsa = (uint[])ssa.Clone();
        bodyErrorSsa[0] = 7;
        EntryClosure.Define<uint, ScalarWords>(default, signature, bodyError, bodyErrorSsa, dependencies, absent, absent, output);
        Check(output[0] == 7 && output.Skip(1).All(value => value == 0), "upstream body error propagation");

        CheckThrows(() => EntryClosure.Define<uint, ScalarWords>(default, [], body, ssa, dependencies, absent, absent, output), "signature length");
        CheckThrows(() => EntryClosure.Define<uint, ScalarWords>(default, signature, [], ssa, dependencies, absent, absent, output), "body length");
        CheckThrows(() => EntryClosure.Define<uint, ScalarWords>(default, signature, body, [], dependencies, absent, absent, output), "SSA length");
        CheckThrows(() => EntryClosure.Define<uint, ScalarWords>(default, signature, body, ssa, [], absent, absent, output), "dependency length");
        CheckThrows(() => EntryClosure.Define<uint, ScalarWords>(default, signature, body, ssa, dependencies, absent, absent, new uint[7]), "output length");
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
