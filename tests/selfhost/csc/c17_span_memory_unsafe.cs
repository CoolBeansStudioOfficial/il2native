using System; using System.Buffers; using System.Runtime.InteropServices; using System.Runtime.CompilerServices;
unsafe class U {
    static int SumSpan(ReadOnlySpan<int> s) { int t = 0; foreach (var x in s) t += x; return t; }
    static void Fill(Span<byte> s, byte v) { for (int i = 0; i < s.Length; i++) s[i] = v; }
    static void Main() {
        int[] arr = { 1, 2, 3, 4, 5 }; Console.WriteLine(SumSpan(arr.AsSpan(1, 3)) + SumSpan(arr) + arr.AsSpan()[^1]); Span<byte> sb = stackalloc byte[8]; Fill(sb, 7); Console.WriteLine(sb.Length + MemoryMarshal.Cast<byte, int>(sb)[0]);
        fixed (int* p = arr) { *(p + 2) = 30; Console.WriteLine(p[2] + (int)(&p[3] - p)); } var mem = new Memory<int>(arr, 1, 3); Console.WriteLine(mem.Span[0] + mem.Length);
        var pool = ArrayPool<int>.Shared; var rent = pool.Rent(10); rent[0] = 5; Console.WriteLine(rent[0] + rent.Length); pool.Return(rent); ref int r = ref arr[2]; r = 99; Console.WriteLine(arr[2] + Unsafe.SizeOf<long>() + sizeof(decimal));
        var s = "hello".AsSpan(); Console.WriteLine(s.Slice(1, 3).ToString() + s.IndexOf('l') + s.StartsWith("he"));
    }
}
