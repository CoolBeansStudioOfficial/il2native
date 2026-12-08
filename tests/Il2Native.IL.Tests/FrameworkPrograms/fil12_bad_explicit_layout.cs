// A type whose explicit layout .NET refuses (an object field overlapped by an int) fails the methods that use it with
// .NET's TypeLoadException when they are called, and the rest of the program runs (ThrowingBodies.BadLayout; with
// IL2NATIVE_NO_THROWING_BODIES the compile fails). dotnet/runtime src/tests Loader/classloader/explicitlayout.
using System;
using System.Runtime.InteropServices;
[StructLayout(LayoutKind.Explicit)]
struct Bad { [FieldOffset(0)] public object O; [FieldOffset(0)] public int I; }
static class P
{
    static void Use() { var b = new Bad(); b.I = 3; Console.WriteLine(b.I); }
    static void Main()
    {
        Console.WriteLine("start");
        try { Use(); } catch (TypeLoadException e) { Console.WriteLine(e.Message); }
        Console.WriteLine("end");
    }
}
