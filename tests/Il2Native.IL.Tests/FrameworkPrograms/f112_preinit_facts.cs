// What the compiler may know of a preinitialized static (docs/PREINIT.md, facts): a static no code writes has the value its
// constructor gave it (a constant, not null, an exact type, which a branch or a call can use); one something writes, or
// whose address is taken, has not; nor has a field of an object in the data that code changes afterwards. The output
// must be .NET's whatever the compiler concluded.
using System;

abstract class Codec { public abstract string Name { get; } public virtual int Width => 1; }
sealed class Plain : Codec { public override string Name => "plain"; }
sealed class Wide : Codec { public override string Name => "wide"; public override int Width => 4; }

sealed class Config
{
    public bool Debug; public int Level; public string Tag; public Codec Codec;
    public Config(bool debug, int level, string tag, Codec c) { Debug = debug; Level = level; Tag = tag; Codec = c; }
}

static class Cfg
{
    public static readonly Config Main = new Config(false, 3, "main", new Plain());
    public static readonly Codec Default = new Plain();
    public static readonly int Const = 21 * 2;
    public static readonly string Greeting = "hello";
    public static int Mode = 1;
    public static readonly int[] Table = { 10, 20, 30 };
    public static Codec Mutable = new Plain();
}

static class Program
{
    static string Pick(Codec c) => (c ?? Cfg.Default).Name;
    static int WidthOf(Codec c) => (c ?? Cfg.Default).Width;
    static void Inc(ref int x) { x += 5; }
    static int Branch() { if (Cfg.Main.Debug) return -1; return Cfg.Main.Level; }
    static string Greet(string s) => (s ?? Cfg.Greeting) + "!";

    static void Main()
    {
        Console.WriteLine(Pick(null) + " " + Pick(new Wide()) + " " + WidthOf(null) + " " + WidthOf(new Wide()));
        Console.WriteLine(Cfg.Const + " " + Greet(null) + " " + Greet("x") + " " + (Cfg.Greeting == null) + " " + (Cfg.Default != null));
        Console.WriteLine(Branch());
        Cfg.Main.Debug = true;
        Console.WriteLine(Branch());
        Cfg.Main.Debug = false;
        Cfg.Main.Level = 8;
        Console.WriteLine(Branch() + " " + Cfg.Main.Tag + " " + Cfg.Main.Codec.Name);
        Inc(ref Cfg.Main.Level);
        Console.WriteLine(Cfg.Main.Level);
        Cfg.Main.Codec = new Wide();
        Console.WriteLine(Cfg.Main.Codec.Name + " " + Cfg.Main.Codec.Width);
        for (int i = 0; i < 3; i++)
        {
            if (Cfg.Mode == 1) Console.WriteLine("mode one at " + i);
            else Console.WriteLine("other mode at " + i);
            Cfg.Mode = 2;
        }
        Cfg.Table[1] += 1;
        Console.WriteLine(Cfg.Table[0] + Cfg.Table[1] + Cfg.Table[2]);
        Console.WriteLine(Cfg.Mutable.Name);
        Cfg.Mutable = new Wide();
        Console.WriteLine(Cfg.Mutable.Name + (Cfg.Mutable is Wide));
        Cfg.Mutable = null;
        Console.WriteLine(Pick(Cfg.Mutable));
    }
}
