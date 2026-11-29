// Reflection over the framework's own types (SPEC 6.6), the shapes packages use on them: string and StringBuilder constructors,
// static methods with overloads (Math.Max), instance methods with out parameters (Dictionary.TryGetValue), generic instances
// (List<int>.Add, Dictionary<string,int>), properties of structs (DateTime.Year), enum parsing, and a type's members by flags.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;

static class Program
{
    static void Main()
    {
        Console.WriteLine(typeof(string).GetConstructor(new[] { typeof(char[]) })!.Invoke(new object[] { new[] { 'a', 'b', 'c' } }));
        Console.WriteLine(Activator.CreateInstance(typeof(string), new object[] { new[] { 'x', 'y' } }));
        Console.WriteLine(((StringBuilder)typeof(StringBuilder).GetConstructor(new[] { typeof(string) })!.Invoke(new object[] { "sb" })).Append('!').ToString());
        var max = typeof(Math).GetMethod("Max", new[] { typeof(int), typeof(int) })!;
        Console.WriteLine(max.Invoke(null, new object[] { 3, 9 }) + " " + max.ReturnType + " " + max.GetParameters().Length);
        Console.WriteLine(typeof(Math).GetMethod("Max", new[] { typeof(double), typeof(double) })!.Invoke(null, new object[] { 2.5, 1.5 }));
        Console.WriteLine(typeof(int).GetMethod("Parse", new[] { typeof(string) })!.Invoke(null, new object[] { "123" }));
        Console.WriteLine(typeof(Convert).GetMethod("ToInt32", new[] { typeof(string) })!.Invoke(null, new object[] { "77" }));
        var dict = new Dictionary<string, int> { ["a"] = 1 };
        var tryGet = typeof(Dictionary<string, int>).GetMethod("TryGetValue")!;
        var args = new object[] { "a", 0 };
        Console.WriteLine(tryGet.Invoke(dict, args) + " " + args[1]);
        args = new object[] { "zz", 5 };
        Console.WriteLine(tryGet.Invoke(dict, args) + " " + args[1]);
        var list = new List<int>();
        typeof(List<int>).GetMethod("Add")!.Invoke(list, new object[] { 4 });
        typeof(List<int>).GetMethod("Add")!.Invoke(list, new object[] { 6 });
        Console.WriteLine(string.Join(",", list) + " " + typeof(List<int>).GetProperty("Count")!.GetValue(list));
        var dt = new DateTime(2020, 5, 17, 13, 45, 0, DateTimeKind.Utc);
        Console.WriteLine(typeof(DateTime).GetProperty("Year")!.GetValue(dt) + " " + typeof(DateTime).GetProperty("DayOfWeek")!.GetValue(dt) + " " + typeof(DateTime).GetMethod("AddDays")!.Invoke(dt, new object[] { 1.0 }));
        Console.WriteLine(typeof(Environment).GetProperty("NewLine")!.GetValue(null) is "\n" or "\r\n");
        Console.WriteLine(typeof(Enum).GetMethod("Parse", new[] { typeof(Type), typeof(string) })!.Invoke(null, new object[] { typeof(DayOfWeek), "Friday" }));
        Console.WriteLine(Enum.GetNames(typeof(DayOfWeek)).Length + " " + string.Join(",", typeof(DayOfWeek).GetFields(BindingFlags.Public | BindingFlags.Static).Take(3).Select(f => f.Name + "=" + (int)f.GetValue(null)!)));
        Console.WriteLine(typeof(string).GetMethods(BindingFlags.Public | BindingFlags.Instance).Count(m => m.Name == "Split") + " " + typeof(string).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Count(m => m.Name == "Substring"));
        Console.WriteLine(typeof(Guid).GetConstructor(new[] { typeof(string) })!.Invoke(new object[] { "12345678-1234-1234-1234-123456789abc" }));
        Console.WriteLine(typeof(TimeSpan).GetField("Zero")!.GetValue(null) + " " + typeof(int).GetField("MaxValue")!.GetValue(null) + " " + typeof(string).GetField("Empty")!.GetValue(null)!.Equals(""));
        Console.WriteLine(typeof(KeyValuePair<string, int>).GetConstructor(new[] { typeof(string), typeof(int) })!.Invoke(new object[] { "k", 2 }));
        Console.WriteLine(typeof(Exception).GetProperty("Message")!.GetValue(new InvalidOperationException("boom")));
        var inv = typeof(Func<int, int>).GetMethod("Invoke")!;
        Func<int, int> twice = x => x * 2;
        Console.WriteLine(inv.Name + " " + inv.ReturnType + " " + inv.GetParameters().Length + " " + inv.Invoke(twice, new object[] { 21 }) + " " + typeof(Func<int, int>).GetMethods().Count(m => m.Name == "Invoke"));
        Console.WriteLine(typeof(object).GetMethod("ToString")!.Invoke(new Uri("http://x.test/a"), null));
    }
}
