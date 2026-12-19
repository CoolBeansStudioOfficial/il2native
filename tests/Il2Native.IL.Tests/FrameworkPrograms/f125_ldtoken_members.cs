// ldtoken of a field, a method and a constructor (what the C# compiler emits for an expression tree over members:
// MethodBase.GetMethodFromHandle, FieldInfo.GetFieldFromHandle): the handle is the member's reflection record, so the trees can be
// read and compiled.
// expect-literal-scan
using System;
using System.Linq.Expressions;
using System.Reflection;

public class Widget
{
    public int Count = 3;
    public static string Label = "w";
    public string Name { get; set; } = "widget";
    public Widget() { }
    public Widget(int count) { Count = count; }
    public string Describe(string prefix) => prefix + Count;
    public static int Twice(int x) => 2 * x;
}

static class Program
{
    static void Main()
    {
        Expression<Func<Widget, int>> field = w => w.Count;
        var mf = (MemberExpression)field.Body;
        Console.WriteLine($"{mf.Member.Name} {mf.Member.MemberType} {mf.Member.DeclaringType!.Name}");
        Expression<Func<Widget, string>> call = w => w.Describe("n=");
        var mc = (MethodCallExpression)call.Body;
        Console.WriteLine($"{mc.Method.Name} {mc.Method.IsStatic} {mc.Method.GetParameters().Length}");
        Expression<Func<int, Widget>> make = n => new Widget(n);
        var ne = (NewExpression)make.Body;
        Console.WriteLine($"{ne.Constructor!.GetParameters().Length} {ne.Constructor.DeclaringType!.Name}");
        Expression<Func<int, int>> stat = x => Widget.Twice(x);
        Console.WriteLine(((MethodCallExpression)stat.Body).Method.Name);
        Expression<Func<string>> sf = () => Widget.Label;
        Console.WriteLine(((MemberExpression)sf.Body).Member.Name);
        Expression<Func<Widget, string>> prop = w => w.Name;
        Console.WriteLine(((MemberExpression)prop.Body).Member.Name + " " + ((MemberExpression)prop.Body).Member.MemberType);
        var w1 = make.Compile()(8);
        Console.WriteLine(field.Compile()(w1) + " " + call.Compile()(w1) + " " + stat.Compile()(21) + " " + sf.Compile()() + " " + prop.Compile()(w1));
    }
}
