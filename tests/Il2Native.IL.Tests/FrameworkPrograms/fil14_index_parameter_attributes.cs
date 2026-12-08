// A property's index parameters (GetIndexParameters) carry the accessor parameter's custom attributes, so the C# runtime
// binder sees [ParamArray] on a params indexer, as Roslyn's DynamicTests.SingleCandidate_ResultIsDynamic_ParamArray_Property
// calls it with a dynamic argument.
using System;
using System.Reflection;

class Tag : Attribute { }

class C
{
    public int this[params int[] a] { get { int s = 0; foreach (var x in a) s = s * 10 + x; return s; } }
    public string this[[Tag] string k, int n] { get => k + n; set { } }

    static void Main()
    {
        foreach (var p in typeof(C).GetProperties())
            foreach (var ip in p.GetIndexParameters())
                Console.WriteLine($"{ip.Name} {ip.Position} {ip.Member.Name} params={ip.IsDefined(typeof(ParamArrayAttribute), false)} tag={ip.IsDefined(typeof(Tag), false)} {ip.GetCustomAttributes(false).Length}");
        dynamic d = 2;
        var c = new C();
        Console.WriteLine(c[1, d, 3]);
    }
}
