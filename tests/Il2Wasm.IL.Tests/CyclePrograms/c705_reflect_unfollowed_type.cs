// live: 1
// SetValue through a Type the type flow cannot follow (GetType() of an object read out of an object[]): the records keep the
// fields of every type the program constructs, so every one of them is settable, and a cycle reflection closes through
// them is still collected as a group. The program's output is .NET's.
using System;
using System.Reflection;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Fox : Tracked { public object Mate; public string Name = "fox"; }
class Hen : Tracked { public object Mate; public string Name = "hen"; }
class Coop { public object[] Pens = new object[2]; }

static class P
{
    static readonly Coop s_coop = new Coop();

    static void Pair(int i)
    {
        object a = i % 2 == 0 ? new Fox() : new Hen(), b = i % 3 == 0 ? new Hen() : new Fox();
        s_coop.Pens[0] = a; s_coop.Pens[1] = b;
        for (int k = 0; k < 2; k++)
        {
            object o = s_coop.Pens[k], other = s_coop.Pens[1 - k];
            foreach (var f in o.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                if (f.FieldType == typeof(object)) f.SetValue(o, other);
                else if (f.FieldType == typeof(string)) f.SetValue(o, (string)f.GetValue(o)! + i);
        }
        if (i == 5) Console.WriteLine(((Hen)a).Name + " " + ((Fox)((Hen)a).Mate).Name);
        s_coop.Pens[0] = s_coop.Pens[1] = null;
    }

    static void Main()
    {
        for (int i = 0; i < 12; i++) Pair(i);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
    }
}
