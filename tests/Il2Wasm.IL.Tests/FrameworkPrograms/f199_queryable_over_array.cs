// IQueryable over an array: Queryable's expression trees are rewritten to Enumerable calls (EnumerableRewriter), which finds each Enumerable method
// by name and makes it generic over the query's types with MethodInfo.MakeGenericMethod, and the iterators those return are made types (shared generic code).
// Reference-type element and key types; a value-type key (OrderBy(p => p.Age), GroupBy(p => p.Age)) or element is a generic method over a value type, which has no code
// (a clear PlatformNotSupportedException, as NativeAOT's), so it is not here.
using System;
using System.Collections.Generic;
using System.Linq;

sealed record Person(string Name, int Age, string City);
sealed record Town(string Name, string Country);

static class Program
{
    static void Main()
    {
        var people = new[] { new Person("Ann", 31, "Oslo"), new Person("Bob", 25, "Rome"), new Person("Cy", 42, "Oslo"), new Person("Di", 25, "Kyiv") };
        var q = people.AsQueryable();
        Console.WriteLine(string.Join(",", q.Where(p => p.Age > 26).Select(p => p.Name)));
        Console.WriteLine(string.Join(",", q.OrderBy(p => p.Name).ThenBy(p => p.City).Select(p => p.Name + p.Age)));
        Console.WriteLine(string.Join(";", q.GroupBy(p => p.City).OrderBy(g => g.Key).Select(g => g.Key + ":" + g.Count())));
        Console.WriteLine(q.Sum(p => p.Age) + " " + q.Count(p => p.City == "Oslo") + " " + q.Any(p => p.Age > 40));
        Console.WriteLine(q.First(p => p.Age == 25).Name + " " + q.Skip(1).Take(2).Count());
        var towns = new[] { new Town("Oslo", "NO"), new Town("Rome", "IT") }.AsQueryable();
        Console.WriteLine(string.Join(",", q.Join(towns, p => p.City, t => t.Name, (p, t) => p.Name + t.Country)));
        Console.WriteLine(string.Join(",", q.Select(p => new { p.Name, Tag = p.City + "!" }).Where(x => x.Tag.StartsWith("O")).Select(x => x.Name)));
    }
}
