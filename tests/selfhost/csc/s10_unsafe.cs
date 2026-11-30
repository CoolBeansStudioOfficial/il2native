using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

unsafe struct Header
{
    public int Length;
    public fixed byte Data[16];
}

[StructLayout(LayoutKind.Explicit)]
struct Overlay
{
    [FieldOffset(0)] public int Whole;
    [FieldOffset(0)] public short Low;
    [FieldOffset(2)] public short High;
}

static unsafe class Program
{
    static int Add(int a, int b) => a + b;
    static int Twice(int a, int b) => 2 * (a + b);

    static void Fill(byte* p, int n, byte v) { for (int i = 0; i < n; i++) p[i] = v; }

    static int Sum(int* p, int n)
    {
        int total = 0;
        for (int* e = p + n; p < e; p++) total += *p;
        return total;
    }

    static void Main()
    {
        int[] array = { 1, 2, 3, 4, 5 };
        fixed (int* p = array) Console.WriteLine(Sum(p, array.Length));
        int* stack = stackalloc int[4];
        for (int i = 0; i < 4; i++) stack[i] = i << 2;
        Console.WriteLine(Sum(stack, 4));
        Header h = default;
        h.Length = 8;
        Fill(h.Data, 16, 0xAB);
        Console.WriteLine(h.Data[5] + h.Length);
        var o = new Overlay { Whole = 0x12345678 };
        Console.WriteLine($"{o.Low:X} {o.High:X}");
        delegate*<int, int, int> f = &Add;
        Console.WriteLine(f(3, 4));
        f = &Twice;
        Console.WriteLine(f(3, 4));
        double d = 1.0;
        long bits = *(long*)&d;
        Console.WriteLine(bits.ToString("X"));
        ref int first = ref Unsafe.As<byte, int>(ref MemoryMarshal.GetReference<byte>(new byte[] { 1, 0, 0, 0, 9 }));
        Console.WriteLine(first);
        void* raw = (void*)0x1000;
        Console.WriteLine((long)raw + sizeof(Header) + sizeof(decimal));
        nint ptr = (nint)Unsafe.AsPointer(ref array[2]) - (nint)Unsafe.AsPointer(ref array[0]);
        Console.WriteLine(ptr);
    }
}
