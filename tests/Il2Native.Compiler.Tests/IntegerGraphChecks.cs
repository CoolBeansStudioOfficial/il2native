using System.Runtime.Loader;
using Il2Native.Compiler.Resident;
using static Il2Native.Compiler.Resident.IntegerGraph;

internal static class IntegerGraphChecks
{
    internal record Case(byte[] Il, uint Instructions, uint Reached, uint Edges, int Result, uint? Last = null);

    internal static IEnumerable<Case> Valid()
    {
        // Both paths enter the same ret with one i32 argument.
        yield return new([0x17, 0x2d, 3, 0x18, 0x2b, 1, 0x19, 0x2a], 6, 6, 6, 3);
        yield return new([0x16, 0x2d, 3, 0x18, 0x2b, 1, 0x19, 0x2a], 6, 6, 6, 2);
        yield return new([0x16, 0x39, 6, 0, 0, 0, 0x17, 0x38, 5, 0, 0, 0,
            0x20, 0x34, 0x12, 0, 0, 0x2a], 6, 6, 6, 0x1234);
        // A carried argument, a decrement and a conditional back edge.
        yield return new([0x19, 0x17, 0x59, 0x25, 0x2d, 0xfb, 0x2a], 6, 6, 6, 0);
        yield return new([0x19, 0x17, 0x59, 0x25, 0x3a, 0xf8, 0xff, 0xff, 0xff, 0x2a], 6, 6, 6, 0);
        yield return new([0x2b, 1, 0x18, 0x1e, 0x2a], 4, 3, 2, 8);
        yield return new([0x2b, 2, 0x18, 0x2a, 0x2b, 0xfc], 4, 4, 3, 2, Last: 4);
        yield return new([0x17, 0x16, 0x2c, 0, 0x2a], 4, 4, 4, 1);
        yield return new([0x18, 0x19, 0x17, 0x2c, 2, 0x26, 0x1a, 0x58, 0x2a], 8, 8, 8, 6);
        yield return new([0x1f, 0x80, 0x65, 0x66, 0x2a], 4, 4, 3, -129);
        yield return new([0x20, 0xff, 0xff, 0xff, 0x7f, 0x17, 0x58, 0x2a], 4, 4, 3, int.MinValue);
        foreach (var (opcode, result) in new (byte, int)[] {
            (0x58, 9), (0x59, 5), (0x5a, 14), (0x5f, 2), (0x60, 7), (0x61, 5) })
            yield return new([0x1d, 0x18, opcode, 0x2a], 4, 4, 3, result);
        yield return new([..new byte[254], 0x15, 0x2a], 256, 256, 255, -1);
    }

    internal static IEnumerable<(byte[] Il, uint Status)> InvalidCases()
    {
        yield return ([0x20, 1, 2], Invalid); // truncated literal
        yield return ([0x17, 0x2d], Invalid);
        yield return ([0x38, 1, 0], Invalid);
        yield return ([0x2b, 1, 0x1f, 1, 0x2a], Invalid); // target inside operand
        yield return ([0x2b, 0xfd, 0x17, 0x2a], Invalid); // before entry
        yield return ([0x2b, 2, 0x17, 0x2a], Invalid); // past end
        yield return ([0x17, 0x2d, 1, 0x18, 0x19, 0x2a], Invalid); // mismatched join
        yield return ([0x17, 0x2b, 0xfd], Invalid); // incompatible back edge
        yield return ([0x58, 0x2a], Invalid);
        yield return ([0x25, 0x2a], Invalid);
        yield return ([0x17, 0x18, 0x2a], Invalid);
        yield return ([0x2a], Invalid);
        yield return ([0x17, 0x00], Invalid);
        yield return ([0x17, 0x17, 0x5b, 0x2a], Unsupported);
        yield return ([..new byte[255], 0x17, 0x2a], CapacityExceeded);
    }

    internal static void Verify(Case sample, byte[] image, uint[] graph, int start)
    {
        var context = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            using var stream = new MemoryStream(image, writable: false);
            var method = context.LoadFromStream(stream).EntryPoint ?? throw new Exception("Missing test entry");
            if (method.Invoke(null, null) is not int actual || actual != sample.Result)
                throw new Exception("Invalid .NET graph fixture");
            int imported = Evaluate(graph, start, sample.Il.Length);
            if (actual != imported) throw new Exception($"Graph returned {imported}, expected {actual}");
        }
        finally { context.Unload(); }
    }

    // Test-only execution of block arguments and successor edges. Never reads IL.
    private static int Evaluate(uint[] graph, int start, int length)
    {
        int pc = 0;
        var args = Array.Empty<int>();
        for (int step = 0; step < 1000; step++)
        {
            if ((uint)pc >= length) throw new Exception("Bad graph successor");
            int row = start + pc * Stride;
            uint Field(int field) => graph[row + field];
            int Operand(int field) => Field(field) == 0 ? 0 : args[Field(field) - 1];
            if (Field(In) != args.Length + 1) throw new Exception("Invalid block argument count");
            int a = Operand(Left), b = Operand(Right);
            uint kind = Field(Kind);
            if (kind == Return) return a;
            int value = unchecked(kind switch
            {
                Constant => (int)Field(Literal), Dup => a, Add => a + b, Subtract => a - b,
                Multiply => a * b, And => a & b, Or => a | b, Xor => a ^ b,
                Negate => -a, Not => ~a, Nop or Pop or Jump or IfTrue or IfFalse => 0,
                _ => throw new Exception("Unexpected graph operation")
            });
            var next = new int[Field(Out) - 1];
            int prefix = next.Length - (int)Field(ResultType);
            Array.Copy(args, next, prefix);
            if (Field(ResultType) == 1) next[^1] = value;
            args = next;
            bool taken = kind == IfTrue && a != 0 || kind == IfFalse && a == 0;
            pc = (int)Field(taken ? Second : First) - 1;
        }
        throw new Exception("Graph did not terminate");
    }
}
