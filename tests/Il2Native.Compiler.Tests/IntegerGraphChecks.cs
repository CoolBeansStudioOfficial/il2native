using static Il2Native.Compiler.Resident.ResidentOps;
using System.Reflection;
using System.Runtime.Loader;
using Il2Native.Compiler.Resident;
using static Il2Native.Compiler.Resident.IntegerGraph;

internal static class IntegerGraphChecks
{
    internal record Callee(int Args, byte[] Il, int Locals = 0, byte[]? Types = null);
    internal record Case(byte[] Il, uint Instructions, uint Reached, uint Edges, int Result, uint? Last = null,
        int Locals = 0, Callee[]? Callees = null, int Methods = 1, int[]? Order = null, bool GenericFixture = false);

    internal static IEnumerable<Case> Valid()
    {
        yield return new([0x06, 0x2a], 2, 2, 1, 0, Locals: 1);
        // A leave with no protected region still discards the full evaluation stack.
        yield return new([0x17, 0x25, 0xde, 1, 0x18, 0x1f, 42, 0x2a], 6, 5, 4, 42);
        yield return new([0x17, 0xdd, 1, 0, 0, 0, 0x00, 0x1f, 42, 0x2a], 5, 4, 3, 42);
        // The cleared edge joins an ordinary branch with an already-empty stack.
        yield return new([0x16, 0x2c, 3, 0x17, 0xde, 0, 0x1f, 42, 0x2a], 6, 6, 6, 42);
        yield return new([0x1b, 0x0d, 0x09, 0x2a], 4, 4, 3, 5, Locals: 4);
        yield return new([0x1a, 0x13, 255, 0x11, 255, 0x2a], 4, 4, 3, 4, Locals: 256);
        yield return new([0x18, 0xfe, 14, 0, 1, 0xfe, 12, 0, 1, 0x2a], 4, 4, 3, 2, Locals: 257);
        // More siblings than workers. All twelve discover the same leaf, which
        // must appear once, after the siblings already queued in reverse RID order.
        int[] siblings = [..Enumerable.Range(2, 12).Reverse()];
        List<byte> calls = [0x16];
        foreach (int rid in siblings) calls.AddRange([0x28, (byte)rid, 0, 0, 6, 0x58]);
        calls.Add(0x2a);
        var fanout = Enumerable.Range(1, 12)
            .Select(i => new Callee(0, [..new byte[i % 3], 0x1f, (byte)i, 0x28, 14,0,0,6, 0x2a]))
            .Append(new Callee(1, [0x02, 0x2a])).ToArray();
        yield return new([..calls], 26, 26, 25, 78, Callees: fanout, Methods: 14,
            Order: [1, ..siblings, 14]);
        // Signed and unsigned extension followed by a logical high-half extraction.
        foreach (byte convert in new byte[] { 0x6a, 0x6e })
            yield return new([0x15, convert, 0x1f, 32, 0x64, 0x69, 0x2a], 6, 6, 5, convert == 0x6a ? -1 : 0);
        foreach (var (convert, value) in new (byte, int)[] { (0x67, -1), (0x68, -1), (0xd1, 65535),
            (0xd2, 255), (0x69, -1), (0x6d, -1) })
            yield return new([0x15, 0x6a, convert, 0x2a], 4, 4, 3, value);
        // Both incoming values are i64, produced at different offsets.
        yield return new([0x17, 0x2d, 4, 0x18, 0x6a, 0x2b, 2, 0x19, 0x6e, 0x69, 0x2a], 9, 9, 9, 3);
        // A wide result, a void call preserving its caller's prefix, and a mixed signature.
        yield return new([0x15, 0x28, 2,0,0,6, 0x69, 0x2a], 4, 4, 3, -1,
            Callees: [new(1, [0x02, 0x6a, 0x2a], Types: [10,8])], Methods: 2);
        yield return new([0x1d, 0x17, 0x6a, 0x28, 2,0,0,6, 0x2a], 5, 5, 4, 7,
            Callees: [new(1, [0x2a], Types: [1,10])], Methods: 2);
        yield return new([0x1d, 0x6a, 0x18, 0x28, 2,0,0,6, 0x2a], 5, 5, 4, 5,
            Callees: [new(2, [0x02, 0x03, 0x6a, 0x59, 0x69, 0x2a], Types: [8,10,8])], Methods: 2);
        // 42 six-byte callers plus a four-byte leaf span 256 IL bytes.
        var chain = Enumerable.Range(3, 41)
            .Select(rid => new Callee(0, [0x28, (byte)rid, 0, 0, 6, 0x2a]))
            .Append(new Callee(0, [0x00, 0x00, 0x1b, 0x2a])).ToArray();
        yield return new([0x28, 2,0,0,6, 0x2a], 2, 2, 1, 5, Callees: chain, Methods: 43);
        // Two sibling methods share a caller but have no dependency on one another.
        yield return new([0x28, 2,0,0,6, 0x28, 3,0,0,6, 0x58, 0x2a], 4, 4, 3, 7,
            Callees: [new(0, [0x19, 0x2a]), new(0, [0x1a, 0x2a])], Methods: 3);
        // The first argument is below the second on the evaluation stack.
        yield return new([0x1d, 0x18, 0x28, 2,0,0,6, 0x2a], 4, 4, 3, 5,
            Callees: [new(2, [0x02, 0x03, 0x59, 0x2a])], Methods: 2);
        // Repeated calls, transitive discovery, starg and a callee-local slot.
        yield return new([0x18, 0x28, 2,0,0,6, 0x28, 2,0,0,6, 0x2a], 4, 4, 3, 4,
            Callees: [new(1, [0x02, 0x28, 3,0,0,6, 0x0a, 0x06, 0x2a], 1),
                new(1, [0x02, 0x17, 0x58, 0x10, 0, 0x0e, 0, 0x2a])], Methods: 3);
        // Factorial exercises recursive invocation with a live stack prefix.
        yield return new([0x1b, 0x28, 2,0,0,6, 0x2a], 3, 3, 2, 120,
            Callees: [new(1, [0x02, 0x2c, 11, 0x02, 0x02, 0x17, 0x59, 0x28, 2,0,0,6,
                0x5a, 0x2a, 0x17, 0x2a])], Methods: 2);
        // Known numeric instructions in a disconnected block do not reach lowering.
        foreach (byte opcode in new byte[] { 0x5b, 0x5e, 0xd6, 0xdb })
            yield return new([0x2b, 4, 0x17, 0x16, opcode, 0x2a, 0x1f, 42, 0x2a], 7, 3, 2, 42);
        yield return new([0x2b, 2, 0x14, 0x7a, 0x1f, 42, 0x2a], 5, 3, 2, 42);
        yield return new([0x2b, 6, 0x28, 1, 0, 0, 0x2b, 0x26, 0x1f, 42, 0x2a], 5, 3, 2, 42,
            GenericFixture: true);
        // A dead call must not import the unsupported body.
        yield return new([0x2b, 6, 0x28, 2,0,0,6, 0x2a, 0x1a, 0x2a], 5, 3, 2, 4,
            Callees: [new(0, [0x17, 0x6b, 0xc3, 0x26, 0x17, 0x2a])]);
        // Both successors are reachable in SSA. Execution takes the base case.
        yield return new([0x16, 0x2c, 6, 0x28, 1, 0, 0, 6, 0x2a, 0x1c, 0x2a], 6, 6, 5, 6);
        // Two assignments join before ldloc.0.
        yield return new([0x16, 0x2d, 4, 0x19, 0x0a, 0x2b, 2, 0x1d, 0x0a, 0x06, 0x2a],
            9, 9, 9, 3, Locals: 1);
        // A local survives a backward branch with an empty evaluation stack.
        yield return new([0x1b, 0x0a, 0x06, 0x17, 0x59, 0x0a, 0x06, 0x2d, 0xf9, 0x06, 0x2a],
            10, 10, 10, 0, Locals: 1);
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
        const int budget = PeHeaderChecks.GraphBudget;
        yield return new([..new byte[budget - 2], 0x15, 0x2a], budget, budget, budget - 1, -1);

        // Compare -1 with 1. Signed and unsigned relations disagree.
        int[] outcomes = [0, 0, 0, 1, 1, 1, 1, 1, 0, 0];
        for (int i = 0; i < outcomes.Length; i++)
        {
            yield return new([0x15, 0x17, (byte)(0x2e + i), 2, 0x16, 0x2a, 0x17, 0x2a], 7, 7, 6, outcomes[i]);
            yield return new([0x15, 0x17, (byte)(0x3b + i), 2, 0, 0, 0, 0x16, 0x2a, 0x17, 0x2a],
                7, 7, 6, outcomes[i]);
        }
        foreach (var (suffix, result) in new (byte, int)[] { (1, 0), (2, 0), (3, 1), (4, 1), (5, 0) })
            yield return new([0x15, 0x17, 0xfe, suffix, 0x2a], 4, 4, 3, result);
        yield return new([0x17, 0x17, 0xfe, 1, 0x2a], 4, 4, 3, 1);
        foreach (var (selector, result) in new (byte, int)[] { (0x15, 2), (0x16, 3), (0x17, 4), (0x18, 2) })
            yield return new([selector, 0x45, 2,0,0,0, 2,0,0,0, 4,0,0,0,
                0x18,0x2a, 0x19,0x2a, 0x1a,0x2a], 8, 8, 7, result);
        yield return new([0x17, 0x45, 0,0,0,0, 0x1d,0x2a], 4, 4, 3, 7);
        // Three cases and the default all arrive at the same ret with one argument.
        yield return new([0x1b, 0x17, 0x45, 3,0,0,0, ..new byte[12], 0x2a], 4, 4, 6, 5);
        yield return new([0x1b, 0x17, 0x45, 32,0,0,0, ..new byte[128], 0x2a], 4, 4, 35, 5);
        // The case points backwards to IL_0002. Offsets are relative to IL_000e.
        yield return new([0x2b, 2, 0x1a, 0x2a, 0x16, 0x45, 1,0,0,0, 0xf4,0xff,0xff,0xff,
            0x17, 0x2a], 7, 7, 6, 4);
    }

    internal static IEnumerable<(byte[] Il, uint Status)> InvalidCases()
    {
        yield return ([0x21, 1,2,3,4,5,6,7], Invalid);
        yield return ([0x14, 0x7a], Unsupported); // Throw needs an exceptional continuation.
        yield return ([0x17, 0xde, 1, 0x1f, 42, 0x2a], Invalid); // Targets the constant's operand.
        yield return ([0x17, 0xde, 0, 0x2a], Invalid);          // Return lacks its value after the leave.
        foreach (byte opcode in new byte[] { 0x6b, 0x6c })
            yield return ([0x17, opcode, 0x2a], Invalid); // F cannot return as int32
        yield return ([0x22, 1, 2, 3], Invalid);
        yield return ([0x23, 1, 2, 3, 4, 5, 6, 7], Invalid);
        yield return ([0x2b, 1, 0x22, 0, 0, 0, 0, 0x26, 0x17, 0x2a], Invalid);
        yield return ([0x17, 0x6b, 0x2c, 0, 0x17, 0x2a], Invalid);
        yield return ([0x17, 0x18, 0x6b, 0xfe, 1, 0x2a], Invalid);
        // One F32 and one F64 predecessor reach the same stack slot.
        // The resident compiler must defer rather than use visit-order precision.
        yield return ([0x17, 0x2d, 4, 0x17, 0x6b, 0x2b, 2, 0x17, 0x6c, 0x26, 0x17, 0x2a], Unsupported);
        yield return ([0x17, 0x5b, 0x2a], Invalid);
        yield return ([0x17, 0x17, 0x6a, 0x5e, 0x2a], Invalid);
        yield return ([0x17, 0x6a, 0x2a], Invalid); // wrong return width
        yield return ([0x17, 0x6a, 0x18, 0x58, 0x69, 0x2a], Invalid);
        yield return ([0x17, 0x18, 0x6a, 0x62, 0x2a], Invalid);
        yield return ([0x17, 0x6a, 0x45, 0,0,0,0, 0x17, 0x2a], Invalid);
        // Same depth and top type, incompatible prefix under the top value.
        yield return ([0x17, 0x2d, 5, 0x18, 0x6a, 0x17, 0x2b, 2, 0x19, 0x17, 0x26, 0x69, 0x2a], Invalid);
        yield return ([0x28, 1, 0], Invalid);
        yield return ([0x28, 2, 0, 0, 6, 0x2a], Unsupported);
        yield return ([0x17, 0x28, 1, 0, 0, 6, 0x2a], Invalid);
        yield return ([0x06, 0x2a], Invalid);
        yield return ([0x02, 0x2a], Invalid);
        yield return ([0xfe, 12, 0], Invalid);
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
        yield return ([0x17, 0x6b, 0xc3, 0x26, 0x17, 0x2a], Unsupported);
        yield return ([0xfe], Invalid);
        yield return ([0x17, 0x2e, 0, 0x2a], Invalid);
        yield return ([0x16, 0x45, 0xff,0xff,0xff,0xff, 0x17,0x2a], Invalid);
        yield return ([0x16, 0x45, 2,0,0,0, 0,0,0,0, 0x17,0x2a], Invalid);
        yield return ([0x16, 0x45, 1,0,0,0, 0xff,0xff,0xff,0xff, 0x17,0x2a], Invalid);
        yield return ([0x16, 0x45, 1,0,0,0, 2,0,0,0, 0x17,0x2a], Invalid);
        // An invalid switch edge is still invalid in a dead block.
        yield return ([0x2b, 10, 0x16, 0x45, 1,0,0,0, 0xff,0xff,0xff,0xff, 0x17,0x2a], Invalid);
        yield return ([..new byte[PeHeaderChecks.GraphBudget - 1], 0x17, 0x2a], CapacityExceeded);
    }

    internal static void Verify(Case sample, byte[] image, uint[] graph, int start, int width)
    {
        if (sample.Il is [0x16, 0x2c, 6, 0x28, ..])
        {
            int call = start + 3 * Stride;
            if (graph[call + Kind] != Call || graph[call + Literal] != 0x06000001 ||
                graph[call + In] != 1 || graph[call + Out] != 2 || graph[call + ResultType] != 1)
                throw new Exception("Invalid recursive call graph");
        }
        int end = start + width - 1;
        if (graph[end] != sample.Methods) throw new Exception("Wrong reached method count");
        if (sample.Order is { } order)
        {
            int offset = 0;
            for (int i = 0; i < order.Length; i++)
            {
                int slot = end - (i + 1) * MethodQueue.Fields;
                int rid = order[i];
                int length = rid == 1 ? sample.Il.Length : sample.Callees![rid - 2].Il.Length;
                if (graph[slot] != 0x06000000 + rid || graph[slot + 2] != offset || graph[slot + 3] != length)
                    throw new Exception("Unstable directory order or overlapping method ranges");
                offset += length;
            }
        }
        var context = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            using var stream = new MemoryStream(image, writable: false);
            var method = context.LoadFromStream(stream).EntryPoint ?? throw new Exception("Missing test entry");
            if (method.Invoke(null, null) is not int actual || actual != sample.Result)
                throw new Exception("Invalid .NET graph fixture");
            long imported = Evaluate(graph, start, end, 0x06000001, [], 0);
            if (actual != imported) throw new Exception($"Graph returned {imported}, expected {actual}");
        }
        catch (Exception error)
        {
            throw new Exception($"Failed entry IL {Convert.ToHexString(sample.Il)}", error);
        }
        finally { context.Unload(); }
    }

    internal static void VerifyFixture(ImportResult result, uint token)
    {
        int end = result.GraphWidth - 1;
        var methods = typeof(Fixture).GetMethods(BindingFlags.Static | BindingFlags.DeclaredOnly |
            BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => m.Name != "Unused" && !m.Name.StartsWith("Export", StringComparison.Ordinal))
            .ToDictionary(m => (uint)m.MetadataToken);
        if (result.Graph[end] != methods.Count || result.Graph[end - MethodQueue.Fields] != token)
            throw new Exception($"Incomplete fixture directory (status {result.Ssa[0]})");

        // Compare every reached method separately. Main's checksum alone could
        // mask compensating errors, or leave a branch of a helper untested.
        long[] values = [0, 1, -1, 2, -3, 4, 5, 6, 7, 15, 16, 31, 32, 33, 63, 64, 65,
            127, 128, 255, 256, 32767, 32768, 65535, 65536, int.MinValue, int.MaxValue,
            0x123456789abcdef, long.MinValue, long.MaxValue, -4294967297L];
        int cases = 0;
        for (int i = 0; i < result.Graph[end]; i++)
        {
            int slot = end - MethodQueue.Fields * (i + 1);
            uint target = result.Graph[slot];
            if (!methods.Remove(target, out var method)) throw new Exception($"Unexpected method {target:x}");
            var parameters = method.GetParameters();
            if (result.Graph[slot + 1] != parameters.Length ||
                result.Graph[slot + 3] != method.GetMethodBody()!.GetILAsByteArray()!.Length)
                throw new Exception($"Wrong shape for {method.Name}");
            int samples = parameters.Length switch { 0 => 1, 1 => values.Length, _ => values.Length * 3 };
            for (int sample = 0; sample < samples; sample++)
            {
                object[] inputs = new object[parameters.Length];
                for (int p = 0; p < inputs.Length; p++)
                {
                    long value = values[(sample + p * (1 + sample / values.Length)) % values.Length];
                    // Bound only loop trip counts. Shift counts keep their full range.
                    if ((method.Name == "Rotate" && p == 2) || (method.Name == "Accumulate" && p == 0))
                        value = sample % 13 - 2;
                    inputs[p] = Box(parameters[p].ParameterType, value);
                }
                long expected = Convert.ToInt64(method.Invoke(null, inputs));
                long actual = Evaluate(result.Graph, 0, end, target, inputs.Select(x => Convert.ToInt64(x)).ToArray(), 0);
                if (actual != expected)
                    throw new Exception($"{method.Name}({string.Join(", ", inputs)}) returned {actual}, expected {expected}");
                cases++;
            }
        }
        Console.WriteLine($"PASS: {cases} resident SSA comparisons against .NET across {result.Graph[end]} methods.");
    }

    private static object Box(Type type, long value) => unchecked(Type.GetTypeCode(type) switch
    {
        TypeCode.Int32 => (int)value, TypeCode.Int64 => value,
        TypeCode.SByte => (sbyte)value, TypeCode.Byte => (byte)value,
        TypeCode.Int16 => (short)value, TypeCode.UInt16 => (ushort)value,
        TypeCode.Char => (char)value, TypeCode.Boolean => (value & 1) != 0,
        _ => throw new Exception($"Unexpected fixture type {type}")
    });

    private static long Narrow(long value, uint type) => unchecked(type switch
    {
        IntegerSignatures.Boolean or IntegerSignatures.U1 => (byte)value,
        IntegerSignatures.I1 => (sbyte)value, IntegerSignatures.I2 => (short)value,
        IntegerSignatures.Char or IntegerSignatures.U2 => (ushort)value,
        IntegerSignatures.I4 or IntegerSignatures.U4 => (int)value,
        IntegerSignatures.I8 or IntegerSignatures.U8 => value,
        IntegerSignatures.Void => 0,
        _ => throw new Exception($"Unexpected storage type {type}")
    });

    // Test-only execution of block arguments and successor edges. Never reads IL.
    private static long Evaluate(uint[] graph, int root, int end, uint token, long[] parameters, int depth)
    {
        if (depth > 64) throw new Exception("Unexpected recursion");
        int slot = end - MethodQueue.Fields;
        while (slot >= end - MethodQueue.Fields * (int)graph[end] && graph[slot] != token)
            slot -= MethodQueue.Fields;
        if (slot < end - MethodQueue.Fields * (int)graph[end] || graph[slot + 1] != parameters.Length)
            throw new Exception("Invalid call target");
        int start = root + (int)graph[slot + 2] * Stride, length = (int)graph[slot + 3];
        if (graph[start + Frame] >> 16 != parameters.Length) throw new Exception("Invalid frame");
        int pc = 0;
        long[] locals = new long[graph[start + Frame] & 0xffff];
        var args = Array.Empty<long>();
        for (int step = 0; step < 4096; step++)
        {
            if ((uint)pc >= length) throw new Exception("Bad graph successor");
            int row = start + pc * Stride;
            uint Field(int field) => graph[row + field];
            long Operand(int field) => Field(field) == 0 ? 0 : args[Field(field) - 1];
            if (Field(In) != args.Length + 1) throw new Exception("Invalid block argument count");
            long a = Operand(Left), b = Operand(Right);
            uint kind = Field(Kind);
            uint storage = Field(Storage);
            if (kind == Return) return Narrow(a, storage);
            if (kind == StoreLocal) locals[Field(Literal)] = Narrow(a, storage);
            if (kind == StoreArgument) parameters[Field(Literal)] = Narrow(a, storage);
            bool wide = Field(ResultType) == 2;
            int witness = start + ((int)Field(Top) - 1) * Stride;
            bool wideInput = Field(Top) != 0 && graph[witness + ResultType] == 2;
            ulong Unsigned(long x) => wideInput ? unchecked((ulong)x) : unchecked((uint)x);
            long value = unchecked(kind switch
            {
                LoadArgument => Narrow(parameters[Field(Literal)], storage), StoreArgument => 0,
                Call => Evaluate(graph, root, end, Field(Literal), Field(Arity) == 0 ? [] :
                    args[((int)Field(Left) - 1)..(int)Field(Right)], depth + 1),
                Constant64 => (long)Field(High) << 32 | Field(Literal),
                ConvertInteger => storage == IntegerSignatures.U8 ? (long)Unsigned(a) : Narrow(a, storage),
                ShiftLeft => wide ? a << (int)b : (int)a << (int)b,
                ShiftRight => wide ? a >> (int)b : (int)a >> (int)b,
                ShiftRightUn => wide ? a >>> (int)b : (int)a >>> (int)b,
                Constant => (int)Field(Literal), Dup => a, Add => a + b, Subtract => a - b,
                LoadLocal => locals[Field(Literal)], StoreLocal => 0,
                Multiply => a * b, And => a & b, Or => a | b, Xor => a ^ b,
                Negate => -a, Not => ~a, Nop or Pop or Jump or Leave or IfTrue or IfFalse or Switch => 0,
                >= BranchEqual and <= BranchLtUn => 0,
                Equal => a == b ? 1 : 0, Greater => a > b ? 1 : 0, Less => a < b ? 1 : 0,
                GreaterUn => Unsigned(a) > Unsigned(b) ? 1 : 0, LessUn => Unsigned(a) < Unsigned(b) ? 1 : 0,
                _ => throw new Exception("Unexpected graph operation")
            });
            var next = new long[Field(Out) - 1];
            int prefix = next.Length - (Field(ResultType) == 0 ? 0 : 1);
            Array.Copy(args, next, prefix);
            if (Field(ResultType) != 0) next[^1] = wide ? value : unchecked((int)value);
            args = next;
            bool taken = unchecked(kind switch
            {
                IfTrue => a != 0, IfFalse => a == 0, BranchEqual => a == b, BranchNe => a != b,
                BranchGe => a >= b, BranchGt => a > b, BranchLe => a <= b, BranchLt => a < b,
                BranchGeUn => Unsigned(a) >= Unsigned(b), BranchGtUn => Unsigned(a) > Unsigned(b),
                BranchLeUn => Unsigned(a) <= Unsigned(b), BranchLtUn => Unsigned(a) < Unsigned(b),
                _ => false
            });
            uint dest = kind == Switch && unchecked((uint)a) < Field(Literal)
                ? graph[row + (1 + a) * Stride + Literal] : Field(taken ? Second : First);
            pc = (int)dest - 1;
        }
        throw new Exception("Graph did not terminate");
    }
}
