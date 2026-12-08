// keep-metadata: Plugins.Hidden
// The project setting that keeps a type's metadata whole (SPEC 4.3, Il2NativeKeepMetadata): Plugins.Hidden is found by a name the
// program reads at run time (nothing names it), and every member of it is there, with its attributes: fields, properties,
// methods, constructors; Type.GetType with a constant name finds Plugins.Named without the setting.
using System;
using System.Linq;
using System.Reflection;

namespace Plugins
{
    [Obsolete("old", false)]
    public class Hidden
    {
        public int Level = 3;
        private string secret = "s3";
        public static int Count = 2;
        [Obsolete("name")] public string Name { get; set; } = "hidden";
        public Hidden() { }
        public Hidden(int level) { Level = level; }
        public string Describe(string prefix) => prefix + Name + Level + secret;
        private int Twice(int x) => 2 * x;
        public static string Make() => "made";
    }

    public class Named { public int Value = 8; public override string ToString() => "named" + Value; }
}

static class Program
{
    static void Main(string[] args)
    {
        string[] names = { "Plugins.Hidden", "Plugins.Missing" };
        var t = Type.GetType(names[args.Length])!;
        Console.WriteLine(t.FullName);
        Console.WriteLine("fields: " + string.Join(",", t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).Select(f => f.Name)));
        Console.WriteLine("properties: " + string.Join(",", t.GetProperties().Select(p => p.Name)));
        Console.WriteLine("methods: " + string.Join(",", t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(m => m.Name)));
        Console.WriteLine("ctors: " + t.GetConstructors().Length);
        var o = Activator.CreateInstance(t, 7)!;
        Console.WriteLine(t.GetMethod("Describe")!.Invoke(o, new object[] { ">" }));
        Console.WriteLine(t.GetMethod("Twice", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(o, new object[] { 21 }));
        Console.WriteLine(t.GetMethod("Make")!.Invoke(null, null));
        Console.WriteLine("attrs: " + t.GetCustomAttributes(false).Length + " " + t.GetProperty("Name")!.GetCustomAttributes(false).Length + " " + ((ObsoleteAttribute)t.GetProperty("Name")!.GetCustomAttributes(false)[0]).Message);
        // a constant name
        var named = Type.GetType("Plugins.Named")!;
        Console.WriteLine(named.GetField("Value")!.GetValue(Activator.CreateInstance(named)));
        Console.WriteLine("none: " + (Type.GetType("Plugins.Nothing") == null));
    }
}
