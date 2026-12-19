#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Text;
using System.Xml.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Reach;

/// <summary>The feature switches a program is compiled with (SPEC 4.3: feature switches folded): the values .NET's
/// browser-wasm target gives them, then the project's own (its runtimeconfig.json's configProperties, which is where
/// RuntimeHostConfigurationOption items and MSBuild's feature properties such as EventSourceSupport land). A switch
/// with no value here is unknown: nothing that depends on it is folded.</summary>
public sealed class Features
{
    static readonly Features s_defaults = new(new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // (the browser-wasm SDK's defaults: EventSourceSupport=false; the IL front end's CoreLib is invariant, as
        // Constants.Known folds GlobalizationMode.Invariant; resources are kept: UseSystemResourceKeys=false)
        ["System.Diagnostics.Tracing.EventSource.IsSupported"] = "false",
        ["System.Globalization.Invariant"] = "true",
        ["System.Resources.UseSystemResourceKeys"] = "false",
        // (NativeAOT's: there is no Reflection.Emit, so Expression.Compile's delegates are the interpreter's, made by the
        // object-array thunks of the delegate types (Microsoft.NETCore.Native.targets: CanEmitObjectArrayDelegate=false);
        // RuntimeFeature.IsDynamicCodeSupported and IsDynamicCodeCompiled are false, Constants.Known)
        ["System.Linq.Expressions.CanEmitObjectArrayDelegate"] = "false",
        // (the browser-wasm workload's UseSizeOptimizedLinq=true (WasmFeatures.props; the Blazor WebAssembly SDK's targets
        // too), a trimmed RuntimeHostConfigurationOption (Microsoft.NET.Sdk.targets): Enumerable.IsSizeOptimized, a
        // [FeatureSwitchDefinition] property, folded by FeatureSwitchDefinitions below. Its paths construct none of the
        // speed-optimized iterators that Iterator<T>.Select<TResult>, LINQ's generic virtual method, fans out over.)
        ["System.Linq.Enumerable.IsSizeOptimized"] = "true",
    }.ToImmutableDictionary(StringComparer.Ordinal));

    readonly ImmutableDictionary<string, string> _values;
    public static Features Default => s_defaults;
    internal string Key { get; }

    Features(ImmutableDictionary<string, string> values)
    {
        _values = values;
        var key = new StringBuilder();
        foreach (var (name, value) in values.OrderBy(v => v.Key, StringComparer.Ordinal))
        {
            key.Append(name.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(name);
            key.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        }
        Key = Convert.ToBase64String(Encoding.UTF8.GetBytes(key.ToString()));
    }

    public string? Value(string name) => _values.GetValueOrDefault(name);

    public bool? Bool(string name) => Value(name) is { } v ? string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) : null;

    /// <summary>Read one build's runtime configuration. The default is never modified.</summary>
    public static Features FromRuntimeConfig(string path)
    {
        if (!File.Exists(path)) return Default;
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("runtimeOptions", out var ro) || !ro.TryGetProperty("configProperties", out var cp)) return Default;
        var values = Default._values.ToBuilder();
        foreach (var p in cp.EnumerateObject())
        {
            // The compiler's CoreLib is invariant whatever the project says.
            if (p.Name != "System.Globalization.Invariant")
                values[p.Name] = p.Value.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.True => "true", System.Text.Json.JsonValueKind.False => "false",
                    _ => p.Value.ToString(),
                };
        }
        return new(values.ToImmutable());
    }
}

/// <summary>ILLink's substitutions (the ILLink.Substitutions.xml resource each assembly may carry, CoreLib's included:
/// tools/BuildCoreLib embeds the runtime's), applied as the trimmer applies them: a method's body replaced by a stub
/// that returns a constant (or nothing), a static field's value fixed, each one only under the feature switch values it
/// names (Features). The compiler compiles the stub as the method's body, and the constant propagation (Sccp.cs) knows
/// the value at each call, so code behind a switch that is off is never reached (IL2NATIVE_NO_SUBSTITUTIONS=1: none).</summary>
public sealed class Substitutions
{
    public sealed record Stub(bool HasValue, long Value);

    readonly Features _features;
    internal string FeatureKey => _features.Key;
    internal RuntimeIntrinsicInputs IntrinsicInputs { get; }
    internal bool NoThreads => IntrinsicInputs.NoThreads;
    public Substitutions(Features? features = null) : this(features, default) { }
    internal Substitutions(Features? features, RuntimeIntrinsicInputs inputs)
    {
        _features = features ?? Features.Default;
        IntrinsicInputs = inputs;
    }

    readonly Dictionary<MethodDesc, Stub> _methods = new();
    readonly Dictionary<FieldDesc, long> _fields = new();
    readonly HashSet<ModuleDesc> _loaded = [];
    /// <summary>Imports run on several threads at once : a module's table is loaded whole before any read
    /// sees it. Uncontended after the first load of each module.</summary>
    readonly object _lock = new();
    /// <summary>IL2NATIVE_NO_SUBSTITUTIONS=1 (settable: the tests turn substitutions off and on in one process).</summary>
    public static bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SUBSTITUTIONS") == "1";

    public Stub? Method(MethodDesc m)
    {
        if (Off || m.GetTypicalMethodDefinition() is not EcmaMethod em) return null;
        lock (_lock) { Load(em.Module); return _methods.GetValueOrDefault(em); }
    }

    public long? Field(FieldDesc f)
    {
        if (Off || f.GetTypicalFieldDefinition() is not EcmaField ef) return null;
        lock (_lock) { Load(ef.Module); return _fields.TryGetValue(ef, out var v) ? v : null; }
    }

    /// <summary>IL2NATIVE_NO_FEATURE_SWITCH_DEFS=1: a [FeatureSwitchDefinition] property is not folded (only the XML's stubs).</summary>
    public static readonly bool NoFeatureSwitchDefinitions = Environment.GetEnvironmentVariable("IL2NATIVE_NO_FEATURE_SWITCH_DEFS") == "1";
    /// <summary>IL2NATIVE_FEATURE_SWITCH_DEFS_BREAK=1 (test switch, the rule broken): a [FeatureSwitchDefinition] getter's stub
    /// returns the opposite of its switch's value.</summary>
    static readonly bool s_featureSwitchDefsBreak = Environment.GetEnvironmentVariable("IL2NATIVE_FEATURE_SWITCH_DEFS_BREAK") == "1";
    /// <summary>IL2NATIVE_SUBSTITUTIONS_BREAK=1 (test switch, the rule broken): a substitution that names a feature switch
    /// applies under the switch's other value.</summary>
    static readonly bool s_substitutionsBreak = Environment.GetEnvironmentVariable("IL2NATIVE_SUBSTITUTIONS_BREAK") == "1";

    void Load(EcmaModule module)
    {
        if (!_loaded.Add(module)) return;
        LoadXml(module);
        if (!NoFeatureSwitchDefinitions) FeatureSwitchDefinitions(module);
    }

    /// <summary>A static bool property carrying [FeatureSwitchDefinition(name)] whose switch has a value (Features): its getter is a stub
    /// returning that value, as ILLink and ILC treat the attribute (.NET 9 and later; FeatureSwitchDefinitionAttribute's docs). A stub the
    /// XML gives the getter stays.</summary>
    void FeatureSwitchDefinitions(EcmaModule module)
    {
        var md = module.MetadataReader;
        foreach (var th in md.TypeDefinitions)
            foreach (var ph in md.GetTypeDefinition(th).GetProperties())
            {
                var p = md.GetPropertyDefinition(ph);
                foreach (var ah in p.GetCustomAttributes())
                {
                    if (SwitchName(md, md.GetCustomAttribute(ah)) is not { } name || _features.Bool(name) is not { } on) continue;
                    var getter = p.GetAccessors().Getter;
                    if (getter.IsNil) continue;
                    var m = module.GetMethod(getter);
                    if (m.Signature.IsStatic && m.Signature.Length == 0 && m.Signature.ReturnType.IsWellKnownType(WellKnownType.Boolean))
                        _methods.TryAdd(m, new Stub(true, on != s_featureSwitchDefsBreak ? 1 : 0));
                }
            }
    }

    /// <summary>The switch's name when the attribute is System.Diagnostics.CodeAnalysis.FeatureSwitchDefinitionAttribute, else null.</summary>
    static string? SwitchName(MetadataReader md, CustomAttribute a)
    {
        StringHandle tn, tns;
        if (a.Constructor.Kind == HandleKind.MemberReference)
        {
            var parent = md.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference) return null;
            var tr = md.GetTypeReference((TypeReferenceHandle)parent);
            (tn, tns) = (tr.Name, tr.Namespace);
        }
        else if (a.Constructor.Kind == HandleKind.MethodDefinition)
        {
            var td = md.GetTypeDefinition(md.GetMethodDefinition((MethodDefinitionHandle)a.Constructor).GetDeclaringType());
            (tn, tns) = (td.Name, td.Namespace);
        }
        else return null;
        if (!md.StringComparer.Equals(tn, "FeatureSwitchDefinitionAttribute") || !md.StringComparer.Equals(tns, "System.Diagnostics.CodeAnalysis")) return null;
        // (the blob: prolog 0x0001, then the one string argument)
        var r = md.GetBlobReader(a.Value);
        if (r.Length < 2 || r.ReadUInt16() != 1) return null;
        return r.ReadSerializedString();
    }

    void LoadXml(EcmaModule module)
    {
        var md = module.MetadataReader;
        foreach (var h in md.ManifestResources)
        {
            var r = md.GetManifestResource(h);
            if (!r.Implementation.IsNil || md.GetString(r.Name) != "ILLink.Substitutions.xml") continue;
            var dir = module.PEReader.PEHeaders.CorHeader!.ResourcesDirectory;
            if (!module.PEReader.PEHeaders.TryGetDirectoryOffset(dir, out _)) continue;
            var block = module.PEReader.GetSectionData(dir.RelativeVirtualAddress);
            var reader = block.GetReader((int)r.Offset, block.Length - (int)r.Offset);
            int len = reader.ReadInt32();
            using var xml = new MemoryStream(reader.ReadBytes(len));
            Apply(module, XDocument.Load(xml));
        }
    }

    bool Enabled(XElement e)
    {
        var feature = (string?)e.Attribute("feature");
        if (feature == null) return true;
        var want = (string?)e.Attribute("featurevalue") ?? "true";
        var have = _features.Value(feature);
        bool on = have == null ? string.Equals((string?)e.Attribute("featuredefault"), "true", StringComparison.OrdinalIgnoreCase)
            : string.Equals(have, want, StringComparison.OrdinalIgnoreCase);
        return on != s_substitutionsBreak;
    }

    void Apply(EcmaModule module, XDocument doc)
    {
        var name = module.Assembly.GetName().Name;
        foreach (var asm in doc.Root!.Elements("assembly"))
        {
            if ((string?)asm.Attribute("fullname") is { } fn && fn != name) continue;
            if (!Enabled(asm)) continue;
            foreach (var t in asm.Elements("type")) ApplyType(module, t, null);
        }
    }

    void ApplyType(EcmaModule module, XElement te, MetadataType? outer)
    {
        if (!Enabled(te)) return;
        var full = (string?)te.Attribute("fullname");
        if (full == null) return;
        MetadataType? type = outer;
        if (outer == null)
        {
            var parts = full.Split('/');
            int dot = parts[0].LastIndexOf('.');
            type = module.GetType(Encoding.UTF8.GetBytes(dot < 0 ? "" : parts[0][..dot]), Encoding.UTF8.GetBytes(dot < 0 ? parts[0] : parts[0][(dot + 1)..]), throwIfNotFound: false) as MetadataType;
            for (int i = 1; i < parts.Length && type != null; i++) type = type.GetNestedType(Encoding.UTF8.GetBytes(parts[i]));
        }
        else type = outer.GetNestedType(Encoding.UTF8.GetBytes(full));
        if (type == null) return;
        foreach (var me in te.Elements("method"))
        {
            if (!Enabled(me) || (string?)me.Attribute("body") != "stub") continue;
            var sig = (string?)me.Attribute("signature");
            var m = type.GetMethods().FirstOrDefault(x => Signature(x) == sig);
            if (m == null) continue;
            var value = (string?)me.Attribute("value");
            var rt = m.Signature.ReturnType;
            if (rt.IsVoid) { _methods[m] = new Stub(false, 0); continue; }
            if (value == null) value = "0";
            if (Parse(value) is long v && rt.IsPrimitive) _methods[m] = new Stub(true, v);
        }
        foreach (var fe in te.Elements("field"))
        {
            if (!Enabled(fe)) continue;
            var f = type.GetField(Encoding.UTF8.GetBytes((string?)fe.Attribute("name") ?? ""));
            if (f == null || !f.IsStatic || !f.FieldType.IsPrimitive) continue;
            if (Parse((string?)fe.Attribute("value") ?? "") is long v) _fields[f] = v;
        }
        foreach (var nt in te.Elements("type")) ApplyType(module, nt, type);
    }

    static long? Parse(string s) => s.ToLowerInvariant() switch
    {
        "true" => 1, "false" => 0,
        _ => long.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null,
    };

    /// <summary>ILLink's method signature text: "ReturnType Name(Param1,Param2)", types by full name.</summary>
    public static string Signature(MethodDesc m)
    {
        var sb = new StringBuilder();
        sb.Append(TypeName(m.Signature.ReturnType)).Append(' ').Append(m.GetName()).Append('(');
        for (int i = 0; i < m.Signature.Length; i++) { if (i > 0) sb.Append(','); sb.Append(TypeName(m.Signature[i])); }
        return sb.Append(')').ToString();
    }

    static string TypeName(TypeDesc t) => t switch
    {
        ArrayType a => TypeName(a.ElementType) + (a.IsSzArray ? "[]" : "[" + new string(',', a.Rank - 1) + "]"),
        ByRefType r => TypeName(r.ParameterType) + "&",
        PointerType p => TypeName(p.ParameterType) + "*",
        MetadataType mt => (mt.ContainingType is MetadataType ct ? TypeName(ct) + "/" : mt.GetNamespace().Length > 0 ? mt.GetNamespace() + "." : "") + mt.GetName()
            + (mt.HasInstantiation && !mt.IsTypeDefinition ? "<" + string.Join(",", Enumerable.Range(0, mt.Instantiation.Length).Select(i => TypeName(mt.Instantiation[i]))) + ">" : ""),
        _ => t.ToString()!,
    };
}
