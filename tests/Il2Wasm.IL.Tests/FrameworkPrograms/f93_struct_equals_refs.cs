// ValueType.Equals and GetHashCode (a struct without its own) over a field that is a struct holding references, and a
// Nullable of one: the field is boxed to be compared and hashed, and the box counts the references it holds (as
// MemberwiseClone does). It used to throw NotSupportedException ("comparing a struct field with references"); Roslyn's
// own interpolated-string and switch lowering reaches it (the self-hosted C# compiler, tools/selfhost-csc.sh).
using System;
using System.Collections.Generic;

struct Name { public string S; public object O; }
struct Pair { public Name N; public int K; }
struct Wrap { public Name? M; public double D; }
class Tag { public int V; public override bool Equals(object o) => o is Tag t && t.V == V; public override int GetHashCode() => V; }
struct Holder { public Pair P; public Tag T; }

static class Program
{
    static Name Make(string s, int t) => new Name { S = s, O = new Tag { V = t } };

    static int Main()
    {
        var a = new Pair { N = Make("x" + 1, 4), K = 2 };
        var b = new Pair { N = Make("x" + 1, 4), K = 2 };
        var c = new Pair { N = Make("y", 4), K = 2 };
        Console.WriteLine(a.Equals(b) + " " + a.Equals(c) + " " + (a.GetHashCode() == b.GetHashCode()) + " " + a.Equals((object)null));
        var w1 = new Wrap { M = Make("m", 1), D = 1.5 };
        var w2 = new Wrap { M = Make("m", 1), D = 1.5 };
        var w3 = new Wrap { M = null, D = 1.5 };
        Console.WriteLine(w1.Equals(w2) + " " + w1.Equals(w3) + " " + (w1.GetHashCode() == w2.GetHashCode()) + " " + w3.Equals(new Wrap { M = null, D = 1.5 }));
        var d = new Dictionary<Pair, string> { [a] = "first" };
        Console.WriteLine(d.TryGetValue(b, out var v) + " " + v + " " + d.ContainsKey(c));
        var set = new HashSet<Holder>();
        for (int i = 0; i < 100; i++) set.Add(new Holder { P = new Pair { N = Make("n" + i % 10, i % 10), K = i % 10 }, T = new Tag { V = i % 10 } });
        Console.WriteLine(set.Count);
        var list = new List<Pair>();
        for (int i = 0; i < 50; i++) list.Add(new Pair { N = Make("k" + i % 5, i % 5), K = i % 5 });
        Console.WriteLine(list.IndexOf(new Pair { N = Make("k3", 3), K = 3 }) + " " + list.LastIndexOf(new Pair { N = Make("k3", 3), K = 3 }) + " " + list.Contains(c));
        return 0;
    }
}
