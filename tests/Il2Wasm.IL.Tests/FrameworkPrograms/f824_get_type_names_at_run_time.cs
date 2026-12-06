// Type.GetType of names made at run time (no constant reaches the call, so the runtime parses them: TypeInfo.GetTypeByName's
// reader): every part of the grammar .NET's TypeNameParser reads (leading spaces, nested types, escapes, generic arguments bare
// and in brackets, assembly-qualified arguments, vectors, by-refs, assembly names with properties), and its errors: null for a name that does not parse or names nothing, and with throwOnError the exception and
// position .NET gives (ArgumentException "typeName@n", TypeLoadException, FileNotFoundException, MakeGenericType's own).
// Arrays the program never makes other than vectors of its types (T[*], T[,], jagged, of a made instance) are made arrays,
// shift 4 piece C's; their names are its tests'.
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
