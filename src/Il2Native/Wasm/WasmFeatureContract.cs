using System.Text;
using Il2Native.IL;

namespace Il2Native.Wasm;

public enum WasmFeaturePolicy { Permitted, Required, Forbidden }

/// <summary>Policy for the in-house core emitter. Not part of the program, its low IR or layout.</summary>
public sealed record WasmFeatures(
    WasmFeaturePolicy Exceptions = WasmFeaturePolicy.Permitted,
    WasmFeaturePolicy Memory64 = WasmFeaturePolicy.Permitted,
    WasmFeaturePolicy BulkMemory = WasmFeaturePolicy.Permitted,
    WasmFeaturePolicy Simd = WasmFeaturePolicy.Permitted,
    WasmFeaturePolicy Threads = WasmFeaturePolicy.Permitted)
{
    /// <summary>Apply one command line or package setting of the form feature=policy.</summary>
    public WasmFeatures WithSetting(string setting)
    {
        int separator = setting.IndexOf('=');
        if (separator <= 0) throw new ArgumentException($"expected a WASM feature setting of the form feature=policy, got '{setting}'");
        WasmFeaturePolicy policy = setting[(separator + 1)..] switch
        {
            "required" => WasmFeaturePolicy.Required,
            "permitted" => WasmFeaturePolicy.Permitted,
            "forbidden" => WasmFeaturePolicy.Forbidden,
            _ => throw new ArgumentException($"unknown WASM feature policy in '{setting}'"),
        };
        return setting[..separator] switch
        {
            "exceptions" => this with { Exceptions = policy },
            "memory64" => this with { Memory64 = policy },
            "bulk-memory" => this with { BulkMemory = policy },
            "simd" => this with { Simd = policy },
            "threads" => this with { Threads = policy },
            _ => throw new ArgumentException($"unknown WASM feature in '{setting}'"),
        };
    }
}

[Flags]
internal enum WasmFeature : byte { None = 0, Exceptions = 1, Memory64 = 2, BulkMemory = 4, Simd = 8, Threads = 16 }

internal readonly record struct WasmFeatureContract(string HostAbi, WasmFeature Required, WasmFeature Forbidden)
{
    internal const string DiagnosticId = "IL2N0007";

    internal static Diagnostic? Resolve(string hostAbi, WasmFeatures? options, out WasmFeatureContract contract)
    {
        var p = options ?? new();
        contract = default;
        if (!Enum.IsDefined(p.Exceptions) || !Enum.IsDefined(p.Memory64) || !Enum.IsDefined(p.BulkMemory) ||
            !Enum.IsDefined(p.Simd) || !Enum.IsDefined(p.Threads))
            return Error("unknown WASM feature policy");
        if (p.Memory64 == WasmFeaturePolicy.Required)
            return Error("memory64 is required but this profile uses wasm32 linear memory");
        WasmFeature required = 0, forbidden = 0;
        Add(WasmFeature.Exceptions, p.Exceptions);
        Add(WasmFeature.Memory64, p.Memory64);
        Add(WasmFeature.BulkMemory, p.BulkMemory);
        Add(WasmFeature.Simd, p.Simd);
        Add(WasmFeature.Threads, p.Threads);
        contract = new(hostAbi, required, forbidden);
        return null;

        void Add(WasmFeature feature, WasmFeaturePolicy policy)
        {
            if (policy == WasmFeaturePolicy.Required) required |= feature;
            if (policy == WasmFeaturePolicy.Forbidden) forbidden |= feature;
        }
    }

    internal Diagnostic? Validate(WasmFeatureUse actual)
    {
        foreach (var (flag, name) in Names)
            if ((Forbidden & actual.Value & flag) != 0)
                return Error($"WASM feature {name} is forbidden but is needed by {actual.Witness(flag)}");
        return null;
    }

    internal CustomSection Section(WasmFeature used) => new("il2native.features", Encoding.UTF8.GetBytes(
        $"host {HostAbi}\nwidth 32\nrequired {Spell(Required)}\nused {Spell(used)}\n"));

    static string Spell(WasmFeature flags) => string.Join(",", s_names.Where(x => (flags & x.Flag) != 0).Select(x => x.Name));
    static Diagnostic Error(string message) => new(DiagnosticSeverity.Error, DiagnosticId, message);

    static ReadOnlySpan<(WasmFeature Flag, string Name)> Names => s_names;
    static readonly (WasmFeature Flag, string Name)[] s_names =
    [
        (WasmFeature.Exceptions, "exceptions"), (WasmFeature.Memory64, "memory64"),
        (WasmFeature.BulkMemory, "bulk-memory"), (WasmFeature.Simd, "simd"), (WasmFeature.Threads, "threads"),
    ];
}

internal sealed class WasmFeatureUse
{
    readonly Dictionary<WasmFeature, string> _witnesses = [];
    internal WasmFeature Value { get; private set; }
    internal string Witness(WasmFeature flag) => _witnesses[flag];

    internal void Add(WasmFeature flag, string witness)
    {
        if ((Value & flag) != 0) return;
        Value |= flag;
        _witnesses.Add(flag, witness);
    }

    internal void Type(ValType type, string witness)
    {
        if (type == ValType.V128) Add(WasmFeature.Simd, witness);
        if (type == ValType.ExnRef) Add(WasmFeature.Exceptions, witness);
    }
}