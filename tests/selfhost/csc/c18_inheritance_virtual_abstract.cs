using System; using System.Collections.Generic;
abstract class Base { protected string name; protected Base(string n) { name = n; Init(); } protected virtual void Init() { Console.WriteLine("base " + name); } public abstract int Area(); public virtual string Desc() => name + Area(); public override string ToString() => Desc(); }
class Rect : Base { int w = 2, h; public Rect(int h) : base("rect") { this.h = h; } protected override void Init() { Console.WriteLine("rect init " + w + h); } public override int Area() => w * h; }
sealed class Sq : Rect { public Sq(int s) : base(s) { } public override string Desc() => "sq" + base.Desc(); public new int Area() => 0; }
class Shadow { public int X = 1; } class Shadow2 : Shadow { public new int X = 2; public int Both => X + base.X; }
class V { static void Main() { Base b = new Sq(3); Console.WriteLine(b + " " + b.Area() + ((Sq)b).Area() + new Shadow2().Both); var l = new List<Base> { new Rect(1), new Sq(2) }; l.Sort((x, y) => x.Area().CompareTo(y.Area())); Console.WriteLine(l.Count + (l[0] is Rect ? "r" : "b") + (l[1] as Sq)?.Desc()); } }
