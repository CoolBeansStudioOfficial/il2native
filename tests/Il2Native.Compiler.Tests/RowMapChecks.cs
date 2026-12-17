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
}
