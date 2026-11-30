// A formatted class (sequential layout) held by a structure or a class is laid out inline by the marshaller, null or not: size and
// offsets, StructureToPtr (null leaves zero bytes), PtrToStructure (a new object, or the existing one updated), DestroyStructure.
using System;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)] public class Inner { public int X; public short Y; }
public struct Outer { public byte Tag; public Inner Inner; public int After; }
[StructLayout(LayoutKind.Sequential)] public class OuterClass { public int A; public Inner Inner; public bool Flag; }

static unsafe class Program
{
    static void Dump(IntPtr p, int n)
    {
        var s = "";
        for (int i = 0; i < n; i++) s += ((byte*)p)[i].ToString("x2");
        Console.WriteLine(s);
    }

    static void Main()
    {
        Console.WriteLine(Marshal.SizeOf<Outer>() + " " + Marshal.OffsetOf<Outer>("Inner") + " " + Marshal.OffsetOf<Outer>("After"));
        Console.WriteLine(Marshal.SizeOf<OuterClass>() + " " + Marshal.OffsetOf<OuterClass>("Flag"));
        var native = Marshal.AllocHGlobal(64);
        new Span<byte>((void*)native, 64).Fill(0xAA);
        Marshal.StructureToPtr(new Outer { Tag = 1, Inner = new Inner { X = 2, Y = 3 }, After = 4 }, native, false);
        Dump(native, Marshal.SizeOf<Outer>());
        var back = Marshal.PtrToStructure<Outer>(native);
        Console.WriteLine(back.Tag + " " + back.Inner.X + " " + back.Inner.Y + " " + back.After);
        new Span<byte>((void*)native, 64).Fill(0xAA);
        Marshal.StructureToPtr(new Outer { Tag = 5, Inner = null, After = 6 }, native, false);
        Dump(native, Marshal.SizeOf<Outer>());
        var back2 = Marshal.PtrToStructure<Outer>(native);
        Console.WriteLine(back2.Tag + " " + (back2.Inner?.X ?? -1) + " " + back2.After);
        new Span<byte>((void*)native, 64).Fill(0xAA);
        Marshal.StructureToPtr(new OuterClass { A = 7, Inner = new Inner { X = 8, Y = 9 }, Flag = true }, native, false);
        Dump(native, Marshal.SizeOf<OuterClass>());
        var oc = (OuterClass)Marshal.PtrToStructure(native, typeof(OuterClass));
        Console.WriteLine(oc.A + " " + oc.Inner.X + " " + oc.Inner.Y + " " + oc.Flag);
        Marshal.DestroyStructure<OuterClass>(native);
        Dump(native, Marshal.SizeOf<OuterClass>());
        var existing = new OuterClass { Inner = new Inner() };
        var same = existing.Inner;
        Marshal.PtrToStructure(native, existing);
        Console.WriteLine(existing.A + " " + existing.Inner.X + " " + ReferenceEquals(same, existing.Inner));
        // (what DestroyStructure leaves of the bytes: a plain structure, one with a string, a structure with an embedded class, a class)
        new Span<byte>((void*)native, 64).Fill(0xAA);
        Marshal.StructureToPtr(new Plain { A = 1, B = 2 }, native, false);
        Marshal.DestroyStructure<Plain>(native);
        Dump(native, 8);
        new Span<byte>((void*)native, 64).Fill(0xAA);
        var withString = new WithString { A = 1, S = "x", B = 2 };
        Marshal.StructureToPtr(withString, native, false);
        Marshal.DestroyStructure<WithString>(native);
        Console.WriteLine(Marshal.ReadInt32(native) + " " + Marshal.ReadIntPtr(native, IntPtr.Size) + " " + Marshal.ReadInt32(native, 2 * IntPtr.Size));
        new Span<byte>((void*)native, 64).Fill(0xAA);
        Marshal.StructureToPtr(new Outer { Tag = 1, Inner = new Inner { X = 2, Y = 3 }, After = 4 }, native, false);
        Marshal.DestroyStructure<Outer>(native);
        Dump(native, Marshal.SizeOf<Outer>());
        Marshal.FreeHGlobal(native);
    }

    public struct Plain { public int A; public int B; }
    [StructLayout(LayoutKind.Sequential)] public struct WithString { public int A; [MarshalAs(UnmanagedType.LPStr)] public string S; public int B; }
}
