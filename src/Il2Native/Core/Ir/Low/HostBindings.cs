#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Il2Native.IL.Ir;

// Host bindings (a P/Invoke marked Il2Native.Interop.WebMemberAttribute or JSBodyAttribute): what the middle end found
// of each reached binding, in the IR's terms (no IL type), for the back end's host glue (IHostGlue), which writes the
// host side. The middle end chooses the crossing (how each value goes: the same for any glue); the glue writes the host
// code that takes it apart. The low module's imports of the glue's module are the bindings' stubs.

/// <summary>The member kinds (Il2Native.Interop.WebMemberKind's values), and a [JSBody] import.</summary>
public enum HostKind { Method = 0, Getter = 1, Setter = 2, Constructor = 3, StaticMethod = 4, StaticGetter = 5, StaticSetter = 6, Release = 7, Body = 100 }

/// <summary>How a value crosses.</summary>
public enum HostValue { Void, I32, I64, F32, F64, Bool, String, Handle, Span, Delegate, Task }

/// <summary>A crossing value: its kind and its code in the plan (a span's: its element's).</summary>
public sealed record HostType(HostValue Kind, char Letter)
{
    public bool IsArray { get; init; }
    /// <summary>A ReadOnlySpan: the host does not write it (a copy need not go back).</summary>
    public bool IsReadOnly { get; init; }
    public HostType? Inner { get; init; }
    public HostCallback? Callback { get; init; }

    public string Code => Kind switch
    {
        HostValue.Span => (IsReadOnly ? "{" : "[") + Letter, // (a read-only span is its own binding: the host does not write it back)
        HostValue.Task => "t" + Inner!.Code,
        HostValue.Delegate => "c" + Callback!.Index + "(" + string.Concat(Callback.Params.Select(p => p.Code)) + ")" + Callback.Result.Code,
        _ => Letter.ToString(),
    };

    /// <summary>The low values it crosses as.</summary>
    public VK[] Crossing => Kind switch
    {
        HostValue.Void => [],
        HostValue.I64 => [VK.I64],
        HostValue.F32 => [VK.F32],
        HostValue.F64 => [VK.F64],
        HostValue.Span => [VK.I32, VK.I32],
        _ => [VK.I32],
    };
}

/// <summary>A delegate type the host calls back: its export.</summary>
public sealed class HostCallback
{
    /// <summary>The delegate type's name (for the glue's comments).</summary>
    public required string Name;
    public required HostType[] Params;
    public required HostType Result;
    public int Index;
    public string Export = "";
}

/// <summary>A binding: one member's identity, signature and plan.</summary>
public sealed class HostBinding
{
    /// <summary>The bound method's name (for the glue's comments).</summary>
    public required string Name;
    public required string Entry;
    public HostKind Kind;
    public bool Identity;
    /// <summary>WebMember(AllowShared = true): spans cross as views even over shared memory (no copy).</summary>
    public bool AllowShared;
    public string? Body;
    public string[] ParamNames = [];
    public HostType[] Params = [];
    public HostType Result = null!;
    public string Field = "";
    /// <summary>The module's exports the host code of this binding calls, by role (error, string, thread, release_ref,
    /// reject, cb&lt;n&gt;, resolve:&lt;code&gt;).</summary>
    public readonly SortedDictionary<string, string> Uses = new(StringComparer.Ordinal);

    /// <summary>The interface (the entry before its last dot) and the member (after it).</summary>
    public string Interface => Entry.LastIndexOf('.') is int d and >= 0 ? Entry[..d] : Entry;
    public string Member => Entry.LastIndexOf('.') is int d and >= 0 ? Entry[(d + 1)..] : Entry;
}

/// <summary>Where a string's length and chars are (the host reads them in place).</summary>
public sealed record HostLayout(int StringChars, int StringLength);

/// <summary>A back end's host glue: which bindings it serves, the module the imports are of (each import's field is the
/// binding's, its type the crossing's), and the host files once lowering is done.</summary>
public interface IHostGlue
{
    string Name { get; }
    string ImportModule { get; }
    bool Accepts(HostBinding b, out string? why);
    /// <summary>The host files: (import module, file name, content), deterministic.</summary>
    IEnumerable<(string Module, string File, byte[] Content)> HostFiles(IReadOnlyList<HostBinding> bindings, HostLayout layout);
}
