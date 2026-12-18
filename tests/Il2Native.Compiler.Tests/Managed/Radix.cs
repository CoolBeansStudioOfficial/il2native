// Four stable byte passes over signed 32-bit keys. The last pass flips the
// sign bit so negatives sort before nonnegative keys.
public static class Radix
{
    static int Bucket(int value, int shift) => ((value ^ int.MinValue) >>> shift) & 255;

    static void Pass(int[] input, int shift, int[] output)
    {
        var next = new int[256];
        for (int i = 0; i < input.Length; i++)
        {
            int b = Bucket(input[i], shift);
            next[b] = next[b] + 1;
        }
        int sum = 0;
        for (int i = 0; i < next.Length; i++)
        {
            int count = next[i];
            next[i] = sum;
            sum += count;
        }
        for (int i = 0; i < input.Length; i++)
        {
            int key = input[i];
            int b = Bucket(key, shift);
            output[next[b]] = key;
            next[b] = next[b] + 1;
        }
    }

    static void Sort(int[] keys)
    {
        var tmp = new int[keys.Length];
        for (int shift = 0; shift < 32; shift += 8)
        {
            Pass(keys, shift, tmp);
            (tmp, keys) = (keys, tmp);
        }
    }

    public static int Run(int size, int seed)
    {
        var keys = new int[size];
        for (int i = 0; i < size; i++)
        {
            seed = unchecked(seed * 1664525 + 1013904223);
            keys[i] = (i & 7) == 0 ? -1 : seed;
        }
        Sort(keys);
        int hash = 17;
        for (int i = 0; i < keys.Length; i++)
        {
            if (i > 0 && keys[i - 1] > keys[i]) return 0;
            hash = unchecked(hash * 31 + keys[i]);
        }
        return hash;
    }

    public static int Main()
    {
        int hash = 0;
        for (int i = 0; i < 8; i++)
            hash = unchecked(hash * 31 + Run(129 + i, i));
        return hash;
    }
}
