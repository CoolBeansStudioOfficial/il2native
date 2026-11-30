using System;
using System.Collections.Generic;
using System.Linq;

record Customer(int Id, string Name, string City);
record Order(int Id, int CustomerId, decimal Total);

static class Program
{
    static void Main()
    {
        var customers = new[]
        {
            new Customer(1, "ann", "oslo"), new Customer(2, "bob", "rome"),
            new Customer(3, "cy", "oslo"), new Customer(4, "di", "paris"),
        };
        var orders = new[]
        {
            new Order(10, 1, 50m), new Order(11, 1, 70m), new Order(12, 2, 20m),
            new Order(13, 3, 90m), new Order(14, 3, 10m), new Order(15, 5, 5m),
        };
        var byCity =
            from c in customers
            where c.Name.Length > 1
            orderby c.City descending, c.Name
            group c by c.City into g
            select new { City = g.Key, Count = g.Count(), Names = string.Join("/", g.Select(x => x.Name)) };
        foreach (var g in byCity) Console.WriteLine($"{g.City} {g.Count} {g.Names}");

        var totals =
            from c in customers
            join o in orders on c.Id equals o.CustomerId into mine
            let sum = mine.Sum(o => o.Total)
            where sum > 0
            select (c.Name, sum);
        foreach (var (name, sum) in totals) Console.WriteLine($"{name} {sum}");

        var flat =
            from c in customers
            from o in orders
            where o.CustomerId == c.Id && o.Total >= 50
            select c.Name + o.Id;
        Console.WriteLine(string.Join(",", flat));

        var unmatched = (from o in orders join c in customers on o.CustomerId equals c.Id into cs from c in cs.DefaultIfEmpty() where c is null select o.Id).ToList();
        Console.WriteLine(string.Join(",", unmatched));

        var numbers = Enumerable.Range(1, 20);
        var evens = from n in numbers where n % 2 == 0 select n * n;
        Console.WriteLine(evens.Skip(2).Take(3).Aggregate(0, (a, b) => a + b));
        Console.WriteLine(numbers.Zip(numbers.Skip(1), (a, b) => a * b).Max());
        Console.WriteLine(numbers.GroupBy(n => n % 3).OrderBy(g => g.Key).Select(g => g.Sum()).Last());
    }
}
