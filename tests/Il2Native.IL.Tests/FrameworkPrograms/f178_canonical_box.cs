// A generic class made at run time over a reference type the compiler cannot know (the type is looked up by name): its code is the shared
// canonical code (NativeAOT's __Canon), run for every reference argument. No operation of it depends on the argument.
using System;

sealed class Box<T> where T : class
{
    T? _value;
    public int Sets;
    public T? Get() => _value;
    public void Set(T? value) { _value = value; Sets++; }
    public override string ToString() => "box:" + (_value == null ? "null" : _value.ToString());
}
sealed class Apple { public override string ToString() => "apple"; }
sealed class Pear { public override string ToString() => "pear"; }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        foreach (var name in new[] { "Apple", "Pear" })
        {
            Type closed = typeof(Box<>).MakeGenericType(Type.GetType(name)!);
            object box = Activator.CreateInstance(closed)!;
            Console.WriteLine(closed.Name + " " + closed.GetGenericArguments()[0].Name + " " + box.GetType().Name + " " + box);
            object fruit = Activator.CreateInstance(Type.GetType(name)!)!;
            closed.GetMethod("Set")!.Invoke(box, new[] { fruit });
            Console.WriteLine(box + " " + closed.GetMethod("Get")!.Invoke(box, null) + " " + closed.GetField("Sets")!.GetValue(box));
            // an argument of the wrong type for this instance: Invoke checks it against the exact type argument
            object wrong = Activator.CreateInstance(Type.GetType(name == "Apple" ? "Pear" : "Apple")!)!;
            try { closed.GetMethod("Set")!.Invoke(box, new[] { wrong }); Console.WriteLine("accepted"); }
            catch (ArgumentException e) { Console.WriteLine(e.GetType().Name + ": " + e.Message); }
            Console.WriteLine(box);
        }
    }
}
