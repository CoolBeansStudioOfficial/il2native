// A return value's custom attributes ([return: A], its Param row of sequence 0) through ReturnTypeCustomAttributes and
// ReturnParameter (MemberRecords.ParamAttrsBlob lists them after the parameters'; IL2NATIVE_NO_RETURN_ATTRIBUTES drops them),
// as Roslyn's CodeGenTests.EmitAttributeOnPartialMethodReturnType reads them from a delegate's method.
using System;
using System.Reflection;

class A : Attribute { }
class B : Attribute { public int N; public B(int n) { N = n; } public override string ToString() => "B" + N; }

partial class C
{
    [return: A]
    partial void Bar() { }
}

partial class C
{
    partial void Bar();

    [return: B(7)]
    static int Two([B(1)] int x, [A] string s) => x;

    static void Main()
    {
        var obj = new C();
        var attrs = ((Action)obj.Bar).Method.ReturnTypeCustomAttributes.GetCustomAttributes(false);
        Console.Write(attrs.Length);
        for (int i = 0; i < attrs.Length; i++)
            Console.WriteLine(attrs[i]);
        var two = typeof(C).GetMethod("Two", BindingFlags.NonPublic | BindingFlags.Static)!;
        Console.WriteLine("return: " + string.Join(",", (object[])two.ReturnParameter.GetCustomAttributes(false)));
        foreach (var p in two.GetParameters())
            Console.WriteLine(p.Name + ": " + string.Join(",", (object[])p.GetCustomAttributes(false)));
        Console.WriteLine(Two(3, "x"));
    }
}
