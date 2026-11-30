// Array.CreateInstance(elementType, n) and SetValue/GetValue on it (what Microsoft.Extensions.DependencyInjection does to build an IEnumerable<T>): the element
// type is a Type the program holds, the array is of a type the program makes elsewhere (here only as an IEnumerable's argument).
using System;
using System.Collections.Generic;

interface IPlugin { string Id { get; } }
sealed class PluginA : IPlugin { public string Id => "A"; }
sealed class PluginB : IPlugin { public string Id => "B"; }

static class Program
{
    static object Make(Type element, object[] items)
    {
        Array a = Array.CreateInstance(element, items.Length);
        for (int i = 0; i < items.Length; i++) a.SetValue(items[i], i);
        return a;
    }

    static void Main()
    {
        var plugins = (IEnumerable<IPlugin>)Make(typeof(IPlugin), new object[] { new PluginA(), new PluginB() });
        foreach (var p in plugins) Console.Write(p.Id);
        Console.WriteLine();
    }
}
