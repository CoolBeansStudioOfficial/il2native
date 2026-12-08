// An attribute constructor's object parameter takes what the blob says: an object[] of a byte, a Type and an int[]; a long; an enum.
using System;
using System.Reflection;

public enum Small : short { Answer = 47 }
public sealed class Witness;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class MarkerAttribute(int value, object payload) : Attribute
{
    public int Value { get; } = value;
    public object Payload { get; } = payload;
    public int Label { get; set; }
}

[Marker(7, new object[] { (byte)31, typeof(Witness), new int[] { 37, 41 } }, Label = 11)]
public sealed class One;

[Marker(13, 43L, Label = 17)]
[Marker(19, Small.Answer, Label = 23)]
public sealed class Many;

static class Program
{
    static void Main()
    {
        var one = typeof(One).GetCustomAttribute<MarkerAttribute>()!;
        var payload = (object[])one.Payload;
        Console.WriteLine(one.Value + " " + one.Label + " " + payload.Length);
        foreach (var p in payload) Console.WriteLine(p?.GetType().Name + " " + (p is int[] a ? a[0] + "," + a[1] : p));
        var many = (MarkerAttribute[])typeof(Many).GetCustomAttributes<MarkerAttribute>();
        Console.WriteLine(many.Length);
        foreach (var m in many) Console.WriteLine(m.Value + " " + m.Label + " " + m.Payload.GetType().Name + " " + m.Payload);
        Console.WriteLine((long)many[0].Payload + " " + (Small)many[1].Payload + " " + (byte)payload[0]);
    }
}
