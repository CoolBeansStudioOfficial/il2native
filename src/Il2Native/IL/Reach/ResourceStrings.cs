#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Reach;

/// <summary>Compile-time SR folding (cause 1). A stock library's <c>SR.GetResourceString(key)</c>
/// with a constant key is the string its neutral <c>FxResources.&lt;Assembly&gt;.SR.resources</c> holds for the key:
/// what CoreLib's Generated/SR.g.cs is at build time, done for the IL of the libraries above it. Exact because:
/// <list type="bullet">
/// <item>the library's ILLink substitution fixes <c>SR.UsingResourceKeys()</c> to false (System.Resources.UseSystemResourceKeys
/// is false: Features); with the switch true, or the substitution absent, nothing is folded;</item>
/// <item>globalization is invariant (SPEC 10), so CurrentUICulture is the invariant culture and ResourceManager reads the
/// neutral resources of the assembly itself; there are no satellite assemblies;</item>
/// <item>only a key the .resources has, with a string value, is folded: a missing key (GetResourceString's null) and a
/// non-constant key keep the call.</item>
/// </list>
/// IL2NATIVE_NO_SR_FOLD=1 turns it off (IL2NATIVE_NO_SUBSTITUTIONS=1 too, since it reads the substitution).</summary>
public static class ResourceStrings
{
    /// <summary>IL2NATIVE_NO_SR_FOLD=1 (settable: the tests turn the rule off and on in one process).</summary>
    public static bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SR_FOLD") == "1";
    /// <summary>IL2NATIVE_SR_FOLD_BREAK=1 (test switch, the rule broken): a key the resources have folds to the key itself,
    /// not its string.</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_SR_FOLD_BREAK") == "1";
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeSystemContext, Substitutions> s_subs = new();
    static readonly Dictionary<EcmaModule, Dictionary<string, string>?> s_tables = new();
    static readonly object s_lock = new();

    /// <summary>Whether m is one of a library's SR.GetResourceString(string) or (string, string).</summary>
    public static bool IsGetResourceString(MethodDesc m) =>
        m.Signature.IsStatic && m.Signature.Length is 1 or 2 && m.GetName() == "GetResourceString"
        && m.OwningType is EcmaType { Name: var _ } t && t.GetName() == "SR" && t.GetNamespace() == "System"
        && Enumerable.Range(0, m.Signature.Length).All(i => m.Signature[i].IsString) && m.Signature.ReturnType.IsString;

    /// <summary>The neutral resource string of key in the assembly of m (an SR.GetResourceString), or null when it is not
    /// to be folded.</summary>
    public static string? Value(MethodDesc m, string key)
    {
        if (Off || !IsGetResourceString(m)) return null;
        var t = (EcmaType)m.OwningType;
        var module = (EcmaModule)t.Module;
        lock (s_lock)
        {
            if (!s_tables.TryGetValue(module, out var table)) s_tables[module] = table = Load(module, t);
            return table != null && table.TryGetValue(key, out var v) ? (s_break ? key : v) : null;
        }
    }

    /// <summary>Whether a library's SR has its resource keys off for good: the trimmer's substitution stubs
    /// UsingResourceKeys() false (System.Resources.UseSystemResourceKeys false), so SR.GetResourceString and SR.Format
    /// never take their keys-only paths.</summary>
    public static bool KeysOff(EcmaType sr)
    {
        // (no substitutions, no stub: the keys may be on. Read before the memo, which is the substitutions' answer)
        if (Substitutions.Off) return false;
        lock (s_lock)
        {
            if (s_keysOff.TryGetValue(sr.Module, out bool v)) return v;
            var urk = sr.GetMethods().FirstOrDefault(x => x.GetName() == "UsingResourceKeys" && x.Signature.IsStatic && x.Signature.Length == 0);
            return s_keysOff[sr.Module] = urk != null && s_subs.GetValue(sr.Context, _ => new Substitutions()).Method(urk) is { HasValue: true, Value: 0 };
        }
    }
    // (keyed by the module, which is one object per context: a type key would compare types of different contexts, which the Debug build asserts against)
    static readonly Dictionary<EcmaModule, bool> s_keysOff = new();

    static Dictionary<string, string>? Load(EcmaModule module, EcmaType sr)
    {
        if (!KeysOff(sr)) return null;
        var name = "FxResources." + module.Assembly.GetName().Name + ".SR.resources";
        var md = module.MetadataReader;
        foreach (var h in md.ManifestResources)
        {
            var r = md.GetManifestResource(h);
            if (!r.Implementation.IsNil || md.GetString(r.Name) != name) continue;
            var dir = module.PEReader.PEHeaders.CorHeader!.ResourcesDirectory;
            var block = module.PEReader.GetSectionData(dir.RelativeVirtualAddress);
            var reader = block.GetReader((int)r.Offset, block.Length - (int)r.Offset);
            int len = reader.ReadInt32();
            var table = new Dictionary<string, string>(StringComparer.Ordinal);
            using var rr = new System.Resources.ResourceReader(new MemoryStream(reader.ReadBytes(len)));
            var e = rr.GetEnumerator();
            while (e.MoveNext()) if (e.Key is string k && e.Value is string v) table[k] = v;
            return table;
        }
        return null;
    }
}
