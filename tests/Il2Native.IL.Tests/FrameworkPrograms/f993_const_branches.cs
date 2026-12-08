// Constant branches (Opt/ConstBranches.cs): a select or a branch on a value that becomes a constant only late (a generic
// method's Unsafe.SizeOf<T>, an inlined callee's argument) takes its one side. Pick's condition is a constant in each
// instantiation once it is inlined, and the branch or select made of it goes the way the condition says.
// IL2NATIVE_CONST_BRANCHES_BREAK=1 (the rule broken: a select or a branch on a constant takes the other side) goes the
// other way: each line prints the other sides. IL2NATIVE_CONST_LOCALS_BREAK=1 (a variable whose stores are all constants
// taken as its first store's constant everywhere) reads the wrong constant.
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Pick<T>(int small, int large) => Unsafe.SizeOf<T>() > 4 ? large : small;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Wide(bool wide, int a) => wide ? a * 2 : a + 1;

    static void Main(string[] args)
    {
        Console.WriteLine(Pick<byte>(1, 2) + " " + Pick<long>(1, 2) + " " + Pick<Guid>(10, 20));
        int n = args.Length + 5;
        Console.WriteLine(Wide(true, n) + " " + Wide(false, n));
    }
}
