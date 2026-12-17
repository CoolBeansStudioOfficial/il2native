using Il2Native.Compiler.Resident;

internal static class RowMapChecks
{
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
            var answers = new uint[expected.Length];
            for (int i = 0; i < answers.Length; i++)
            {
                answers[i] = Rule<uint, ScalarWords, ScalarSlice>(default, new ScalarSlice(images[i]),
                    input.AsSpan(i * 3, 3), mask);
                if (answers[i] != (mask ? expected[i] & 0xffffu : expected[i]))
                    throw new Exception($"Map variant {mask}, lane {i} mismatch");
            }
            var words = new WgslWords();
            string value = Rule<string, WgslWords, WgslWords>(words, words, words.Input(3), mask);
            variants.Add(new { shader = words.Finish([value]), answers });
        }
        return new { arena = batch.Bytes.ToArray(), input, variants };
    }
}
