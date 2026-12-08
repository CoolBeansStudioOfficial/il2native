// Shift 4 (D4): Type.MakePointerType. A pointer type the program names (int*) is its own type, so MakePointerType of int is equal to
// typeof(int*); a pointer type the program never names (string*, Pt*, int**) is made at run time, one type per element. Name, FullName,
// Namespace, Assembly, IsPointer, HasElementType, GetElementType and equality as .NET has them; an array of a pointer type; Type.GetType of
// a pointer name.
using System;

public struct Pt { public int X, Y; }

static unsafe class Program
{
    static string Show(Type t) => t.FullName + " | " + t.Name + " | " + t.Namespace + " | " + t.IsPointer + " " + t.HasElementType + " " + t.IsArray
        + " " + t.IsByRef + " " + t.IsValueType + " " + t.IsClass + " | " + t.GetElementType() + " | " + t.Assembly.GetName().Name;

    static void Main()
    {
        var p = typeof(int).MakePointerType();
        Console.WriteLine(p + " " + p.IsPointer + " " + p.GetElementType() + " " + (p == typeof(int*)));
        Console.WriteLine(typeof(string).MakePointerType().MakeArrayType());
        Console.WriteLine(Show(p));
        var sp = typeof(string).MakePointerType();
        Console.WriteLine(Show(sp));
        Console.WriteLine(ReferenceEquals(sp, typeof(string).MakePointerType()) + " " + (sp.GetElementType() == typeof(string)));
        var pt = typeof(Pt).MakePointerType();
        Console.WriteLine(Show(pt));
        var pp = p.MakePointerType();
        Console.WriteLine(Show(pp) + " " + (pp.GetElementType() == p));
        var spp = sp.MakePointerType();
        Console.WriteLine(spp + " " + (spp.GetElementType() == sp) + " " + (spp.GetElementType()!.GetElementType() == typeof(string)));
        Console.WriteLine(Type.GetType("System.Int32*") == typeof(int*));
        Console.WriteLine(sp.MakeArrayType().GetElementType() == sp);
        Console.WriteLine(typeof(int*).MakeArrayType() == typeof(int*[]));
        try { typeof(int).MakeByRefType().MakePointerType(); }
        catch (TypeLoadException e) { Console.WriteLine("TypeLoadException " + e.Message); }
        int v = 5; int* q = &v; Console.WriteLine(*q);
        // arrays of pointer types made at run time: objects as .NET makes them
        var ia = Array.CreateInstance(typeof(int).MakePointerType(), 3);
        Console.WriteLine(ia.Length + " " + ia.Rank + " " + ia.GetType() + " " + (ia.GetType() == typeof(int).MakePointerType().MakeArrayType()));
        var sa = Array.CreateInstance(sp, 4);
        var sb = Array.CreateInstance(sp, 4);
        Console.WriteLine(sa.Length + " " + sa.GetType() + " " + (sa.GetType() == sp.MakeArrayType()) + " " + (sa.GetType().GetElementType() == sp));
        Array.Copy(sa, 1, sb, 0, 3);
        Array.Clear(sb, 0, 2);
        Console.WriteLine(sb.Length + " " + (sa.GetType() == sb.GetType()));
        var pa = Array.CreateInstance(pt, 2);
        Console.WriteLine(pa.GetType() + " " + pa.Length);
        try { ia.GetValue(0); }
        catch (NotSupportedException e) { Console.WriteLine("GetValue " + e.GetType().Name + " " + e.Message); }
        try { sa.SetValue(null, 1); }
        catch (NotSupportedException e) { Console.WriteLine("SetValue " + e.GetType().Name + " " + e.Message); }
        int*[] own = new int*[2]; own[0] = q; Console.WriteLine(own.GetType() + " " + (own.GetType() == typeof(int*[])) + " " + *own[0]);
    }
}
