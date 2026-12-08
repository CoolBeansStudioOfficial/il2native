// Events, GetMember and GetMembers, InvokeMember, nested types and generic instances (SPEC 4.3): GetEvent and GetEvents with
// AddEventHandler and RemoveEventHandler, member kinds and order, InvokeMember for a method, a property and a field,
// GetNestedType(s) with their members, GetGenericTypeDefinition and generic arguments of the types reflection reaches.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

class Bell
{
    public event EventHandler Rang;
    public static event Action<int> Struck;
    public int Count;
    public void Ring() { Rang?.Invoke(this, EventArgs.Empty); }
    public static void Strike(int n) { Struck?.Invoke(n); }
    public class Clapper { public int Weight = 3; public string Hit() => "clap"; }
    private class Hidden { public int Secret = 7; }
    public struct Chime { public int Pitch; }
    public enum Tone { Low, High }
    public int Level { get; set; }
    public string Say(string what) => "say " + what;
}

static class Program
{
    static void Main()
    {
        var bell = new Bell();
        int rang = 0;
        EventHandler h = (s, e) => rang++;
        var ev = typeof(Bell).GetEvent("Rang")!;
        Console.WriteLine("event: " + ev.Name + " " + ev.EventHandlerType + " " + ev.AddMethod!.Name + " " + ev.RemoveMethod!.Name);
        ev.AddEventHandler(bell, h);
        bell.Ring();
        ev.RemoveEventHandler(bell, h);
        bell.Ring();
        Console.WriteLine("rang " + rang);
        foreach (var e in typeof(Bell).GetEvents(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)) Console.WriteLine("events: " + e.Name + (e.AddMethod!.IsStatic ? " static" : ""));
        var struck = new List<int>();
        Action<int> sh = n => struck.Add(n);
        typeof(Bell).GetEvent("Struck")!.AddEventHandler(null, sh);
        Bell.Strike(4);
        Console.WriteLine("struck " + string.Join(",", struck));

        foreach (var m in typeof(Bell).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)) Console.WriteLine("member: " + m.MemberType + " " + m.Name);
        Console.WriteLine("member count: " + typeof(Bell).GetMember("Level").Length + " " + typeof(Bell).GetMember("Level")[0].MemberType);
        Console.WriteLine("InvokeMember: " + typeof(Bell).InvokeMember("Say", BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance, null, bell, new object[] { "hi" }));
        typeof(Bell).InvokeMember("Level", BindingFlags.SetProperty | BindingFlags.Public | BindingFlags.Instance, null, bell, new object[] { 12 });
        Console.WriteLine("property: " + typeof(Bell).InvokeMember("Level", BindingFlags.GetProperty | BindingFlags.Public | BindingFlags.Instance, null, bell, null));
        typeof(Bell).InvokeMember("Count", BindingFlags.SetField | BindingFlags.Public | BindingFlags.Instance, null, bell, new object[] { 3 });
        Console.WriteLine("field: " + typeof(Bell).InvokeMember("Count", BindingFlags.GetField | BindingFlags.Public | BindingFlags.Instance, null, bell, null));

        // nested types
        foreach (var t in typeof(Bell).GetNestedTypes()) Console.WriteLine("nested: " + t.Name + " " + t.IsValueType + " " + t.IsEnum + " " + t.DeclaringType);
        foreach (var t in typeof(Bell).GetNestedTypes(BindingFlags.NonPublic)) Console.WriteLine("nonpublic nested: " + t.Name + " " + t.IsNestedPrivate);
        var clapper = typeof(Bell).GetNestedType("Clapper")!;
        Console.WriteLine("clapper: " + clapper.FullName + " " + clapper.GetField("Weight")!.GetValue(Activator.CreateInstance(clapper)) + " " + clapper.GetMethod("Hit")!.Invoke(Activator.CreateInstance(clapper), null));
        Console.WriteLine("missing nested: " + (typeof(Bell).GetNestedType("Nope") == null));

        // generic types
        var listType = typeof(List<string>);
        Console.WriteLine("generic: " + listType.IsGenericType + " " + listType.GetGenericTypeDefinition() + " " + listType.GetGenericArguments()[0]);
        var dict = typeof(Dictionary<string, int>);
        Console.WriteLine("dict: " + dict.GetGenericTypeDefinition().Name + " " + string.Join(",", dict.GetGenericArguments().Select(a => a.Name)));
        Console.WriteLine("kvp: " + typeof(KeyValuePair<string, int>).GetProperty("Key")!.PropertyType + " " + typeof(KeyValuePair<string, int>).GetProperty("Value")!.PropertyType);
        Console.WriteLine("nullable: " + typeof(int?).GetProperty("HasValue")!.GetValue(5) + " " + typeof(int?).GetProperty("Value")!.GetValue(5));
        // interfaces
        Console.WriteLine("interfaces: " + string.Join(",", typeof(List<int>).GetInterfaces().Select(i => i.Name).OrderBy(x => x, StringComparer.Ordinal).Take(4)));
    }
}
