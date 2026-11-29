// Marshalling a structure or class that holds a SafeHandle or a CriticalHandle, and a sequential class on an automatic-layout base:
// each call's outcome (the exception kind) in order, as the desktop runtime gives them.
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
{
    public Handle() : base(true) { }
    public Handle(IntPtr value) : base(true) { SetHandle(value); }
    protected override bool ReleaseHandle() => true;
}
public struct HoldsHandle { public int A; public Handle H; }
public sealed class Critical : CriticalHandleZeroOrMinusOneIsInvalid
{
    public Critical() { }
    public Critical(IntPtr value) { SetHandle(value); }
    protected override bool ReleaseHandle() => true;
}
public struct HoldsCritical { public int A; public Critical H; }
[StructLayout(LayoutKind.Sequential)] public class HoldsHandleClass { public int A; public Handle H; }
public class AutoBase { public int A; }
[StructLayout(LayoutKind.Sequential)] public class SequentialOnAuto : AutoBase { public int B; }

static unsafe class Program
{
    static void Try(string name, Action a)
    {
        try { a(); Console.WriteLine(name + " ok"); }
        catch (Exception e) { Console.WriteLine(name + " " + e.GetType().Name); }
    }

    static void Main()
    {
        var native = Marshal.AllocHGlobal(64);
        Try("sizeof holds handle", () => Marshal.SizeOf<HoldsHandle>());
        Try("write handle", () => Marshal.StructureToPtr(new HoldsHandle { A = 1, H = new Handle(42) }, native, false));
        Try("read handle", () => Marshal.PtrToStructure<HoldsHandle>(native));
        Try("destroy handle", () => Marshal.DestroyStructure<HoldsHandle>(native));
        Try("write null handle", () => Marshal.StructureToPtr(new HoldsHandle { A = 1, H = null }, native, false));
        Try("sizeof critical", () => Marshal.SizeOf<HoldsCritical>());
        new Span<byte>((void*)native, 64).Fill(0xAA);
        Try("write critical", () => Marshal.StructureToPtr(new HoldsCritical { A = 1, H = new Critical(42) }, native, false));
        Console.WriteLine(Marshal.ReadInt32(native) + " " + Marshal.ReadIntPtr(native, IntPtr.Size));
        new Span<byte>((void*)native, 64).Fill(0xAA);
        Try("write null critical", () => Marshal.StructureToPtr(new HoldsCritical { A = 1, H = null }, native, false));
        Console.WriteLine(Marshal.ReadInt32(native) + " " + Marshal.ReadIntPtr(native, IntPtr.Size));
        Try("read critical", () => Marshal.PtrToStructure<HoldsCritical>(native));
        Try("write handle class", () => Marshal.StructureToPtr(new HoldsHandleClass { A = 1, H = new Handle(42) }, native, false));
        Try("read handle class", () => Marshal.PtrToStructure<HoldsHandleClass>(native));
        Try("sizeof auto base", () => Marshal.SizeOf<SequentialOnAuto>());
        Try("sizeof auto base type", () => Marshal.SizeOf(typeof(SequentialOnAuto)));
        Try("offsetof auto base", () => Marshal.OffsetOf<SequentialOnAuto>("B"));
        Try("write auto base", () => Marshal.StructureToPtr(new SequentialOnAuto { A = 1, B = 2 }, native, false));
        Try("read auto base", () => Marshal.PtrToStructure<SequentialOnAuto>(native));
        Try("read into auto base", () => Marshal.PtrToStructure(native, new SequentialOnAuto()));
        Marshal.FreeHGlobal(native);
    }
}
