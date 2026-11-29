// Each query for attributes makes new attribute objects (and new array payloads), as the runtime does; enumerating one result twice gives
// the same objects (NetWasm's AttributeLifetimeSemantics).
using System;
using System.Collections.Generic;
using System.Reflection;

public sealed class NestedAttribute(int value) : Attribute { public int Value { get; } = value; }
public class MarkerBaseAttribute<T> : Attribute { public virtual T Value { get; set; } = default!; }
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class MarkerAttribute<T>(int[] values) : MarkerBaseAttribute<T>
{
    public static int Calls;
    public int[] Values { get; } = values;
    public int Nested { get; } = typeof(NestedTarget).GetCustomAttribute<NestedAttribute>()!.Value;
    public override T Value { get => base.Value; set { Calls++; base.Value = value; } }
}
[Nested(17)] public class NestedTarget;
[Marker<int>(new[] { 3, 5 }, Value = 7)] public class Target;

static class Program
{
    static void Main()
    {
        var first = typeof(Target).GetCustomAttribute<MarkerAttribute<int>>()!;
        var second = typeof(Target).GetCustomAttribute<MarkerAttribute<int>>()!;
        Console.WriteLine($"{ReferenceEquals(first, second)} {ReferenceEquals(first.Values, second.Values)}");
        first.Values[0] = 99;
        Console.WriteLine($"{second.Values[0]} {first.Value} {second.Nested} {MarkerAttribute<int>.Calls}");
        var results = typeof(Target).GetCustomAttributes<MarkerAttribute<int>>();
        var calls = MarkerAttribute<int>.Calls;
        var e = results.GetEnumerator();
        e.MoveNext();
        var item = e.Current;
        Console.WriteLine(e.MoveNext());
        e.Dispose();
        e = results.GetEnumerator();
        Console.WriteLine($"{e.MoveNext() && ReferenceEquals(item, e.Current)} {MarkerAttribute<int>.Calls == calls}");
        var again = (MarkerAttribute<int>[])typeof(Target).GetCustomAttributes<MarkerAttribute<int>>();
        Console.WriteLine($"{ReferenceEquals(results, again)} {ReferenceEquals(item, again[0])} {MarkerAttribute<int>.Calls}");
    }
}
