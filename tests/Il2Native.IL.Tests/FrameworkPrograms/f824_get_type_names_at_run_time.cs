// Type.GetType of names made at run time (no constant reaches the call, so the runtime parses them: TypeInfo.GetTypeByName's
// reader): every part of the grammar .NET's TypeNameParser reads (leading spaces, nested types, escapes, generic arguments bare
// and in brackets, assembly-qualified arguments, vectors, by-refs, assembly names with properties), and its errors: null for a name that does not parse or names nothing, and with throwOnError the exception and
// position .NET gives (ArgumentException "typeName@n", TypeLoadException, FileNotFoundException, MakeGenericType's own).
// Arrays the program never makes other than vectors of its types (T[*], T[,], jagged, of a made instance) are made arrays,
// the made arrays'; their names are its tests'.
// (.NET on Unix ends a FileNotFoundException's message for an assembly with a newline, as the IL CoreLib does; on Windows it does not)
// oracle: unix
// unix-out: Inner Box`1 List`1 Dictionary`2\n
// unix-out: [] False: null\n
// unix-out: [ ] False: null\n
// unix-out: [No.Such] False: null\n
// unix-out: [System.Int32] False: System.Int32\n
// unix-out: [ System.Int32] False: System.Int32\n
// unix-out: [System.Int32 ] False: null\n
// unix-out: [.System.Int32] False: null\n
// unix-out: [Program+Outer+Inner] False: Program+Outer+Inner\n
// unix-out: [Program+Outer+No] False: null\n
// unix-out: [Program+Outer\\+Inner] False: null\n
// unix-out: [Program\\] False: null\n
// unix-out: [Program\\a] False: null\n
// unix-out: [System.Int32[]] False: System.Int32[]\n
// unix-out: [System.String[]] False: System.String[]\n
// unix-out: [System.String[]&] False: System.String[]&\n
// unix-out: [System.Int32[*,*]] False: null\n
// unix-out: [System.Int32[] False: null\n
// unix-out: [System.Int32]] False: null\n
// unix-out: [System.Int32[]x] False: null\n
// unix-out: [System.Int32, System.Private.CoreLib] False: System.Int32\n
// unix-out: [System.Int32, system.private.corelib] False: System.Int32\n
// unix-out: [System.Int32,] False: null\n
// unix-out: [System.Int32, ,] False: null\n
// unix-out: [System.Int32, NoSuchAsm] False: null\n
// unix-out: [System.Int32, Sys tem] False: null\n
// unix-out: [System.Int32, NoSuchAsm, Version=1.2.3.4, PublicKeyToken=abcd] False: System.IO.FileLoadException: The given assembly name was invalid.\n
// unix-out: [System.Int32, NoSuchAsm, Version=1.2.3.4, PublicKeyToken=0123456789abcdef] False: null\n
// unix-out: [System.Int32, NoSuchAsm, Version=x] False: System.IO.FileLoadException: The given assembly name was invalid.\n
// unix-out: [System.Int32, NoSuchAsm, Flag] False: System.IO.FileLoadException: The given assembly name was invalid.\n
// unix-out: [System.Int32, System.Private.CoreLib, Version=999.0.0.0] False: System.Int32\n
// unix-out: [System.Int32, System.Private.CoreLib, PublicKeyToken=null] False: System.Int32\n
// unix-out: [Program+Box`1[[System.Int32]]] False: Program+Box`1[[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [Program+Box`1[System.Int32]] False: Program+Box`1[[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [Program+Box`1[ [ System.Int32 ] ]] False: null\n
// unix-out: [Program+Box`1[[System.Int32, System.Private.CoreLib]]] False: Program+Box`1[[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [Program+Box`1[[System.Int32, NoSuchAsm]]] False: null\n
// unix-out: [System.Collections.Generic.List`1[[System.String]]] False: System.Collections.Generic.List`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [System.Collections.Generic.Dictionary`2[[System.String],[System.Int32]]] False: System.Collections.Generic.Dictionary`2[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [System.Collections.Generic.Dictionary`2[System.String,System.Int32]] False: System.Collections.Generic.Dictionary`2[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [System.Collections.Generic.List`1[System.Int32] False: null\n
// unix-out: [System.Collections.Generic.List`1[[System.Int32],[System.Int32]]] False: System.ArgumentException: The number of generic arguments provided doesn't equal the arity of the generic type definition. (Parameter 'typeArguments')\n
// unix-out: [No.Such`1[[System.Int32]]] False: null\n
// unix-out: [System.Collections.Generic.List`1[[No.Such]]] False: null\n
// unix-out: [System.Int32[System.String]] False: System.InvalidOperationException: System.Int32 is not a GenericTypeDefinition. MakeGenericType may only be called on a type for which Type.IsGenericTypeDefinition is true.\n
// unix-out: [Program+Box`1] False: Program+Box`1\n
// unix-out: [System.Collections.Generic.List`1] False: System.Collections.Generic.List`1\n
// unix-out: [] True: System.TypeLoadException\n
// unix-out: [ ] True: System.ArgumentException: The name of the type is invalid. (Parameter 'typeName@0')\n
// unix-out: [No.Such] True: System.TypeLoadException\n
// unix-out: [System.Int32] True: System.Int32\n
// unix-out: [ System.Int32] True: System.Int32\n
// unix-out: [System.Int32 ] True: System.TypeLoadException\n
// unix-out: [.System.Int32] True: System.TypeLoadException\n
// unix-out: [Program+Outer+Inner] True: Program+Outer+Inner\n
// unix-out: [Program+Outer+No] True: System.TypeLoadException\n
// unix-out: [Program+Outer\\+Inner] True: System.TypeLoadException\n
// unix-out: [Program\\] True: System.ArgumentException: The name of the type is invalid. (Parameter 'typeName@0')\n
// unix-out: [Program\\a] True: System.ArgumentException: The name of the type is invalid. (Parameter 'typeName@0')\n
// unix-out: [System.Int32[]] True: System.Int32[]\n
// unix-out: [System.String[]] True: System.String[]\n
// unix-out: [System.String[]&] True: System.String[]&\n
// unix-out: [System.Int32[*,*]] True: System.ArgumentException: The name of the type is invalid. (Parameter 'typeName@12')\n
// unix-out: [System.Int32[] True: System.ArgumentException: The name of the type is invalid. (Parameter 'typeName@12')\n
// unix-out: [System.Int32]] True: System.ArgumentException: The name of the type is invalid. (Parameter 'typeName@12')\n
// unix-out: [System.Int32[]x] True: System.ArgumentException: The name of the type is invalid. (Parameter 'typeName@14')\n
// unix-out: [System.Int32, System.Private.CoreLib] True: System.Int32\n
// unix-out: [System.Int32, system.private.corelib] True: System.Int32\n
// unix-out: [System.Int32,] True: System.ArgumentException: The name of the type is invalid. (Parameter 'typeName@12')\n
// unix-out: [System.Int32, ,] True: System.ArgumentException: The name of the type is invalid. (Parameter 'typeName@14')\n
// unix-out: [System.Int32, NoSuchAsm] True: System.IO.FileNotFoundException: Could not load file or assembly 'NoSuchAsm, Culture=neutral, PublicKeyToken=null'. The system cannot find the file specified.\n
// unix-out: \n
// unix-out: [System.Int32, Sys tem] True: System.IO.FileNotFoundException: Could not load file or assembly 'Sys tem, Culture=neutral, PublicKeyToken=null'. The system cannot find the file specified.\n
// unix-out: \n
// unix-out: [System.Int32, NoSuchAsm, Version=1.2.3.4, PublicKeyToken=abcd] True: System.IO.FileLoadException: The given assembly name was invalid.\n
// unix-out: [System.Int32, NoSuchAsm, Version=1.2.3.4, PublicKeyToken=0123456789abcdef] True: System.IO.FileNotFoundException: Could not load file or assembly 'NoSuchAsm, Version=1.2.3.4, Culture=neutral, PublicKeyToken=0123456789abcdef'. The system cannot find the file specified.\n
// unix-out: \n
// unix-out: [System.Int32, NoSuchAsm, Version=x] True: System.IO.FileLoadException: The given assembly name was invalid.\n
// unix-out: [System.Int32, NoSuchAsm, Flag] True: System.IO.FileLoadException: The given assembly name was invalid.\n
// unix-out: [System.Int32, System.Private.CoreLib, Version=999.0.0.0] True: System.Int32\n
// unix-out: [System.Int32, System.Private.CoreLib, PublicKeyToken=null] True: System.Int32\n
// unix-out: [Program+Box`1[[System.Int32]]] True: Program+Box`1[[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [Program+Box`1[System.Int32]] True: Program+Box`1[[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [Program+Box`1[ [ System.Int32 ] ]] True: System.TypeLoadException\n
// unix-out: [Program+Box`1[[System.Int32, System.Private.CoreLib]]] True: Program+Box`1[[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [Program+Box`1[[System.Int32, NoSuchAsm]]] True: System.IO.FileNotFoundException: Could not load file or assembly 'NoSuchAsm, Culture=neutral, PublicKeyToken=null'. The system cannot find the file specified.\n
// unix-out: \n
// unix-out: [System.Collections.Generic.List`1[[System.String]]] True: System.Collections.Generic.List`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [System.Collections.Generic.Dictionary`2[[System.String],[System.Int32]]] True: System.Collections.Generic.Dictionary`2[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [System.Collections.Generic.Dictionary`2[System.String,System.Int32]] True: System.Collections.Generic.Dictionary`2[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]\n
// unix-out: [System.Collections.Generic.List`1[System.Int32] True: System.ArgumentException: The name of the type is invalid. (Parameter 'typeName@46')\n
// unix-out: [System.Collections.Generic.List`1[[System.Int32],[System.Int32]]] True: System.ArgumentException: The number of generic arguments provided doesn't equal the arity of the generic type definition. (Parameter 'typeArguments')\n
// unix-out: [No.Such`1[[System.Int32]]] True: System.TypeLoadException\n
// unix-out: [System.Collections.Generic.List`1[[No.Such]]] True: System.TypeLoadException\n
// unix-out: [System.Int32[System.String]] True: System.InvalidOperationException: System.Int32 is not a GenericTypeDefinition. MakeGenericType may only be called on a type for which Type.IsGenericTypeDefinition is true.\n
// unix-out: [Program+Box`1] True: Program+Box`1\n
// unix-out: [System.Collections.Generic.List`1] True: System.Collections.Generic.List`1\n
using System;
using System.Collections.Generic;

class Program
{
    public class Outer { public class Inner { } }
    public class Box<T> { }

    // (a copy the compiler cannot see through: the name is the runtime's to parse)
    static string Made(string s) => new string(s.ToCharArray());

    static void Show(string name, bool throwOnError)
    {
        try
        {
            var t = Type.GetType(Made(name), throwOnError);
            Console.WriteLine($"[{name}] {throwOnError}: {(t == null ? "null" : t.FullName ?? t.Name)}");
        }
        catch (TypeLoadException e) { Console.WriteLine($"[{name}] {throwOnError}: {e.GetType().FullName}"); }
        catch (Exception e) { Console.WriteLine($"[{name}] {throwOnError}: {e.GetType().FullName}: {e.Message}"); }
    }

    static void Main()
    {
        // (the types the names give, named by the program so they are there to find)
        Console.WriteLine(typeof(Outer.Inner).Name + " " + typeof(Box<int>).Name + " " + typeof(List<string>).Name + " " + typeof(Dictionary<string, int>).Name);
        string[] names =
        {
            "", " ", "No.Such", "System.Int32", " System.Int32", "System.Int32 ", ".System.Int32",
            "Program+Outer+Inner", "Program+Outer+No", "Program+Outer\\+Inner", "Program\\", "Program\\a",
            "System.Int32[]", "System.String[]", "System.String[]&",
            "System.Int32[*,*]", "System.Int32[", "System.Int32]", "System.Int32[]x",
            "System.Int32, System.Private.CoreLib", "System.Int32, system.private.corelib", "System.Int32,", "System.Int32, ,",
            "System.Int32, NoSuchAsm", "System.Int32, Sys tem", "System.Int32, NoSuchAsm, Version=1.2.3.4, PublicKeyToken=abcd", "System.Int32, NoSuchAsm, Version=1.2.3.4, PublicKeyToken=0123456789abcdef",
            "System.Int32, NoSuchAsm, Version=x", "System.Int32, NoSuchAsm, Flag",
            "System.Int32, System.Private.CoreLib, Version=999.0.0.0", "System.Int32, System.Private.CoreLib, PublicKeyToken=null",
            "Program+Box`1[[System.Int32]]", "Program+Box`1[System.Int32]", "Program+Box`1[ [ System.Int32 ] ]",
            "Program+Box`1[[System.Int32, System.Private.CoreLib]]", "Program+Box`1[[System.Int32, NoSuchAsm]]",
            "System.Collections.Generic.List`1[[System.String]]", "System.Collections.Generic.Dictionary`2[[System.String],[System.Int32]]",
            "System.Collections.Generic.Dictionary`2[System.String,System.Int32]",
            "System.Collections.Generic.List`1[System.Int32", "System.Collections.Generic.List`1[[System.Int32],[System.Int32]]",
            "No.Such`1[[System.Int32]]", "System.Collections.Generic.List`1[[No.Such]]", "System.Int32[System.String]",
            "Program+Box`1", "System.Collections.Generic.List`1",
        };
        foreach (var th in new[] { false, true })
            foreach (var n in names) Show(n, th);
    }
}
