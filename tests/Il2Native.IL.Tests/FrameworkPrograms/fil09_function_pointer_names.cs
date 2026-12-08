// A function pointer type's names as CoreCLR gives them: ToString is "Return(Arg, Arg)" with full names (Roslyn's
// CodeGenFunctionPointersTests.Typeof), FullName is null, Name is empty; its return and parameter types are the compiler's
// generic arguments entry of the type (Lower/Runtime2.cs FnPtrIds).
using System;

unsafe static class P
{
    static void Main()
    {
        Show(typeof(delegate*<void>));
        Show(typeof(delegate*<int, string, long>));
        Show(typeof(delegate*<ref int, object[], void>));
        Show(typeof(delegate* unmanaged<int, int>));
    }

    static void Show(Type t)
    {
        Console.WriteLine($"{t} | {t.FullName ?? "null"} | '{t.Name}' | {t.IsFunctionPointer} | {t.ContainsGenericParameters}");
        Console.WriteLine($"  returns {t.GetFunctionPointerReturnType()}, takes [{string.Join(", ", (object[])t.GetFunctionPointerParameterTypes())}]");
    }
}
