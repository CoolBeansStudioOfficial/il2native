using Il2Native.Compiler.Resident;

internal static class RowMapChecks
{
    private readonly struct Swap<T> : IRowStep<T>
    {
        public void Apply(T index, scoped Span<T> state) => (state[0], state[1]) = (state[1], state[0]);
    }

    // Change the rule without changing either executor. Include unaligned slices,
    // short reads, and an index whose byte offset wraps to zero in u32 arithmetic.
    private static T Rule<T, TOps, TSource>(TOps ops, TSource source, ReadOnlySpan<T> args, bool mask)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T word = source.Gather32(args[0], args[1], args[2]);
        return mask ? ops.And(word, ops.Literal(0xffff)) : word;
    }

    internal static object Run()
    {
        CheckProgram();
        byte[] bytes = [1, 2, 3, 4, 5, 6, 7];
        uint[] input = [0,0,1, 0,1,1, 2,0,1, 0,1,3, 4,0,1, 0,0x40000000,4, 0,1,0, 0,0,1];
        uint[] expected = [0x04030201, 0x05040302, 0x06050403, 0x07060504, 0, 0, 0x04030201, 0];
        var images = Enumerable.Repeat(bytes, expected.Length).ToArray();
        images[^1] = [1, 2, 3];
        var batch = PeBatch.Pack(images);
        var variants = new List<object>();
        foreach (bool mask in new[] { false, true })
        {
            var answers = new uint[expected.Length * 3];
            Span<uint> pair = new uint[2];
            for (int i = 0; i < expected.Length; i++)
            {
                answers[3 * i] = Rule<uint, ScalarWords, ScalarSlice>(default, new ScalarSlice(images[i]),
                    input.AsSpan(i * 3, 3), mask);
                if (answers[3 * i] != (mask ? expected[i] & 0xffffu : expected[i]))
                    throw new Exception($"Map variant {mask}, lane {i} mismatch");
                uint iterations = input[3 * i];
                pair[0] = 17;
                pair[1] = 23;
                new ScalarWords().Fold(iterations, pair, new Swap<uint>());
                if (pair[0] != (iterations % 2 == 0 ? 17 : 23) || pair[0] + pair[1] != 40)
                    throw new Exception("Fold lost a previous-state value");
                pair.CopyTo(answers.AsSpan(3 * i + 1));
            }
            var words = new WgslWords();
            var args = words.Input(3);
            string value = Rule<string, WgslWords, WgslWords>(words, words, args, mask);
            string[] swap = [words.Literal(17), words.Literal(23)];
            words.Fold(args[0], swap, new Swap<string>());
            variants.Add(new { shader = words.Finish([value, ..swap]), answers });
        }
        return new { arena = batch.Bytes.ToArray(), input, variants };
    }

    private static void CheckProgram()
    {
        var slot = new RowSlot(0, 1, "value");
        static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Invalid row program accepted");
        }

        var frame = new WgslFrame([slot]);
        Reject(() => frame.Update(slot));
        Reject(() => frame.Read(slot));
        Reject(() => frame.Write(slot with { Width = 2 }));
        frame.Write(slot)[0] = frame.Words.Literal(7);
        Reject(() => frame.Write(slot));
        Reject(() => frame.Finish(slot));
        frame.EndMap();
        frame.Read(slot);
        var deviceInput = frame.Source(slot);
        Reject(() => deviceInput.Store("0u", "0u", "1u"));
        Reject(() => deviceInput.StoreByte("0u", "0u", "1u"));
        Reject(() => frame.Write(slot));

        uint[][] scalarBuffer = [[11, 0]];
        var scalar = new ScalarFrame(scalarBuffer, 1, []);
        scalar.Workspace(slot).Store(0, 7, 1);
        scalar.EndMap();
        var scalarInput = scalar.Source(slot);
        static void RejectScalarWrite(Action write)
        {
            try { write(); }
            catch (IndexOutOfRangeException) { return; }
            throw new Exception("A published scalar row accepted a write");
        }
        RejectScalarWrite(() => scalarInput.Store(0, 0, 1));
        RejectScalarWrite(() => scalarInput.StoreByte(0, 0, 1));
        if (scalarInput.Load(0) != 7 || scalarInput.Load(1) != 0 || scalarBuffer[0][0] != 11) throw new Exception("A published scalar row was mutated");

        var updater = new WgslFrame([slot]);
        updater.Write(slot)[0] = updater.Words.Literal(7);
        updater.EndMap();
        var workspace = updater.Update(slot);
        workspace.Store(workspace.Literal(0), workspace.Load(workspace.Literal(0)), workspace.Literal(1));
        updater.EndMap();
        var update = updater.Finish(slot).Dispatches[^1];
        if (update.Update != slot.Id || !update.Buffers.SequenceEqual([slot.Id]))
            throw new Exception("In-place update must use one declared read-write binding");

        var incomplete = new WgslFrame([slot]);
        incomplete.Write(slot);
        Reject(incomplete.EndMap);

        var first = PeBatch.Pack([[0]]).WebGpuProgram();
        var second = PeBatch.Pack([[0]]).WebGpuProgram();
        if (System.Text.Json.JsonSerializer.Serialize(first) != System.Text.Json.JsonSerializer.Serialize(second))
            throw new Exception("Unstable generated import program");
        // Main and both initializer bodies must share the same kernel.
        var bodySlots = first.Slots.Where(s => s.Name is "raw" or "moduleBodies" or "ownerBodies")
            .Select(s => s.Id).ToHashSet();
        var decoders = first.Dispatches.Where(d => bodySlots.Contains(d.Buffers[^1])).ToArray();
        if (decoders.Length != 3 || decoders.Select(d => d.Kernel).Distinct().Count() != 1)
            throw new Exception("Method body dispatches lost kernel sharing");
    }
}
