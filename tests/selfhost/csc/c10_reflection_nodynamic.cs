using System; using System.Reflection; using System.Linq; using System.Collections.Generic;
[AttributeUsage(AttributeTargets.All)] class TagAttribute : Attribute { public string Name; public TagAttribute(string n) { Name = n; } }
[Tag("cls")] class T1 { [Tag("f")] public int F = 3; public string P { get; set; } = "p"; [Tag("m")] public int M(int a, string b) => a + b.Length; private static int Priv() => 9; public T1() { } public T1(int f) { F = f; } }
class R { static void Main() {
    var t = typeof(T1); Console.WriteLine(t.GetCustomAttribute<TagAttribute>()!.Name + t.GetFields().Length + t.GetProperties().Length + t.GetConstructors().Length);
    var o = Activator.CreateInstance(t, 7)!; var m = t.GetMethod("M")!; Console.WriteLine(m.Invoke(o, new object[] { 2, "xyz" }) + " " + m.GetParameters().Length + m.ReturnType.Name);
    t.GetProperty("P")!.SetValue(o, "q"); Console.WriteLine(t.GetProperty("P")!.GetValue(o)); Console.WriteLine(t.GetMethod("Priv", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null));
    Console.WriteLine(string.Join(",", t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(x => x.Name).OrderBy(x => x)));
    var g = typeof(List<>).MakeGenericType(typeof(int)); Console.WriteLine(g.Name + g.GetGenericArguments()[0].Name + typeof(Dictionary<string, int>).FullName);
} }
