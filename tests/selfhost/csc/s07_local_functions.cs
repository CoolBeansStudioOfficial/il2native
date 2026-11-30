using System;
using System.Collections.Generic;
using System.Linq;

static class Program
{
    static IEnumerable<int> Fib(int limit)
    {
        int a = 0, b = 1;
        return Generate();
        IEnumerable<int> Generate()
        {
            while (a < limit)
            {
                yield return a;
                (a, b) = (b, a + b);
            }
        }
    }

    static Func<int> Counter(int start, int step)
    {
        int value = start;
        int Next() { value += step; return value; }
        return Next;
    }

    static int Fact(int n)
    {
        return Inner(n, 1);
        static int Inner(int k, int acc) => k <= 1 ? acc : Inner(k - 1, acc * k);
    }

    static string Describe(int n)
    {
        string suffix = n % 2 == 0 ? "even" : "odd";
        string Label(string prefix) => prefix + n + suffix;
        Func<string, string> upper = s => Label(s).ToUpperInvariant();
        return upper("n=");
    }

    static void Main()
    {
        Console.WriteLine(string.Join(",", Fib(50)));
        var c = Counter(10, 5);
        Console.WriteLine(c() + c() + c());
        Console.WriteLine(Fact(8));
        Console.WriteLine(Describe(7));
        var actions = new List<Action>();
        for (int i = 0; i < 3; i++)
        {
            int copy = i;
            actions.Add(() => Console.WriteLine(copy * 10));
        }
        foreach (var a in actions) a();
        int total = 0;
        void Add(int x) => total += x;
        Enumerable.Range(1, 5).ToList().ForEach(Add);
        Console.WriteLine(total);
        Func<int, int, int> mul = (int a, int b = 2) => a * b;
        Console.WriteLine(mul(3, 4));
        var memo = new Dictionary<int, long>();
        long F(int n) => n < 2 ? n : memo.TryGetValue(n, out var v) ? v : memo[n] = F(n - 1) + F(n - 2);
        Console.WriteLine(F(40));
    }
}
