#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace Il2Native.IL.Plugins;

/// <summary>Plugins are .NET libraries loaded in-process (SPEC 12.1): the compiler loads the assembly into its own load
/// context, so the plugin binds to the compiler's own Il2Native.IL (and the type system it exposes), and makes one
/// instance of each public class that implements <see cref="IPlugin"/> and has a parameterless constructor.</summary>
public static class PluginLoader
{
    /// <summary>The plugins of a library file. A library with none is an error (a wrong file named on a command line).</summary>
    public static List<IPlugin> Load(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException($"plugin library not found: {path}");
        // (loaded once: the same file named twice is the same assembly)
        var asm = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => !a.IsDynamic && string.Equals(a.Location, full, StringComparison.OrdinalIgnoreCase))
            ?? AssemblyLoadContext.Default.LoadFromAssemblyPath(full);
        var found = new List<IPlugin>();
        foreach (var t in SafeTypes(asm))
            if (t is { IsClass: true, IsAbstract: false, IsPublic: true } && typeof(IPlugin).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) != null)
                found.Add((IPlugin)Activator.CreateInstance(t)!);
        if (found.Count == 0) throw new InvalidOperationException($"{path} has no public class implementing Il2Native.IL.Plugins.IPlugin with a parameterless constructor");
        return found;
    }

    static IEnumerable<Type> SafeTypes(Assembly a)
    {
        try { return a.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null)!; }
    }
}
