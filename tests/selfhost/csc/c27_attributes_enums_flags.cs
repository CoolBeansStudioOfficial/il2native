using System; using System.ComponentModel; using System.Linq; using System.Diagnostics; using System.Runtime.CompilerServices;
[Flags] enum Perm : ushort { None = 0, R = 1, W = 2, X = 4, RW = R | W, All = 7 }
enum Lvl { Low = -1, Mid, High = 10 }
[Obsolete("old", false)] class Old { }
class Meta { [DefaultValue(5)] public int V { get; set; } [Conditional("DEBUG")] static void Dbg() { } [MethodImpl(MethodImplOptions.AggressiveInlining)] static int Inl(int x) => x + 1;
  static string Who([CallerMemberName] string m = "", [CallerLineNumber] int ln = 0) => m + ln;
  static void Main() { var p = Perm.R | Perm.X; Console.WriteLine(p + " " + (p & Perm.R) + p.HasFlag(Perm.W) + (int)Perm.All + (Perm)3 + (Perm)8 + Enum.Parse<Perm>("W, X") + string.Join(",", Enum.GetNames<Lvl>()) + Enum.GetValues<Lvl>().Max() + ((Lvl)10).ToString() + (Lvl)5 + Enum.IsDefined(typeof(Lvl), 0) + typeof(Perm).GetEnumUnderlyingType().Name);
    Console.WriteLine(Who() + Inl(1) + typeof(Meta).GetProperty("V")!.GetCustomAttributes(false).Length + (Attribute.IsDefined(typeof(Old), typeof(ObsoleteAttribute)))); Console.WriteLine(nameof(Perm.RW) + default(Perm) + unchecked((Perm)(-1))); } }
