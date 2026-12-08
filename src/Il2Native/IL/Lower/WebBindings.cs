#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

// Web API bindings. A P/Invoke marked Il2Native.Interop.WebMemberAttribute or JSBodyAttribute
// (recognized by full name: a package may define them itself) is a binding: when lowering first reaches a call of it,
// its identity (entry, kind, identity flag, body), C# signature and marshalling plan are collected here, the build's
// back end's host glue (IHostGlue, HostBindings.cs: Wasm/HostGlueJs.cs today) chooses the module import the stub calls, and the stub
// marshals to it. A P/Invoke never reached is never lowered, so it is neither an import nor in the host code. Once
// lowering is done the backend writes the host side from the final round's bindings (AddWebBindingFiles). No WebIDL, no
// web knowledge: names are taken at face value.
//
// The crossing (the C# side, the same for any backend): numbers as their wasm types; bool as i32; a string as the
// string object's address (the caller holds it for the call; its UTF-16 chars are read in place); a string result as a
// new string the host made through il2native_web_string (owned by the stub's caller); Il2Native.Interop.JSHandle as its
// one int; Span<T>, ReadOnlySpan<T> and T[] of a number type as address and length; a delegate as its address, retained
// for the host (il2native_web_release_ref lets it go); Task and Task<T> as a promise id the host gives, tracked by
// WebBinding.Track until the host settles it (il2native_web_resolve<n>, il2native_web_reject).
public sealed partial class IlCompiler
{
    /// <summary>The build's host glue (CompileOptions.WebBinding): the back end's (IBackEnd.HostGlue), its first unless set.</summary>
    internal IHostGlue WebBackend { get => _webGlue ??= BackEnd.HostGlue(BackEnd.HostGlues[0])!; set => _webGlue = value; }
    IHostGlue? _webGlue;

    /// <summary>The host files the final round's bindings need, shared by the rounds (each round writes it; the last wins).</summary>
    sealed class WebOutput { public readonly List<(string Name, byte[] Content)> Files = []; public readonly List<(string Module, string File)> Modules = []; }
    WebOutput _webOutput = new();

    readonly Dictionary<string, WebBinding> _webBindings = new(StringComparer.Ordinal);
    readonly Dictionary<string, LowFunction> _webImports = new(StringComparer.Ordinal);
    readonly Dictionary<TypeDesc, WebCallback> _webCallbacks = new();
    readonly Dictionary<string, LowFunction> _webExports = new(StringComparer.Ordinal);

    /// <summary>The generated host files (name, content) a host needs beside the module.</summary>
    public IEnumerable<(string Name, byte[] Content)> GeneratedFilesBesideModule() => _webOutput.Files;

    const string InteropNs = "Il2Native.Interop";

    static bool IsWebBinding(EcmaMethod em) => em.HasCustomAttribute(InteropNs, "WebMemberAttribute") || em.HasCustomAttribute(InteropNs, "JSBodyAttribute");

    /// <summary>A Web API binding's stub, or what it throws when the binding cannot be made.</summary>
    LowFunction WebBindingFunction(MethodDesc m, EcmaMethod em, PInvokeMetadata md, string entry)
    {
        var b = new WebBinding { Method = m, Entry = entry };
        if (em.GetDecodedCustomAttribute(InteropNs, "WebMemberAttribute") is { } wm)
        {
            b.Kind = (WebKind)Convert.ToInt32(wm.FixedArguments[0].Value);
            if (b.Kind is < WebKind.Method or > WebKind.Release) return WebUnsupported(m, $"the member kind {(int)b.Kind}");
            b.Identity = wm.NamedArguments.FirstOrDefault(a => a.Name == "Identity").Value is true;
            b.AllowShared = wm.NamedArguments.FirstOrDefault(a => a.Name == "AllowShared").Value is true;
        }
        else
        {
            var jb = em.GetDecodedCustomAttribute(InteropNs, "JSBodyAttribute")!.Value;
            b.Kind = WebKind.Body;
            b.Body = jb.FixedArguments[0].Value as string ?? "";
        }
        var sig = m.Signature;
        b.ParamNames = new string[sig.Length];
        var mdr = em.MetadataReader;
        foreach (var ph in mdr.GetMethodDefinition(em.Handle).GetParameters())
        {
            var p = mdr.GetParameter(ph);
            if (p.SequenceNumber >= 1 && p.SequenceNumber <= sig.Length && !p.Name.IsNil) b.ParamNames[p.SequenceNumber - 1] = mdr.GetString(p.Name);
        }
        for (int i = 0; i < sig.Length; i++) b.ParamNames[i] ??= "arg" + i;
        b.Params = new WebType[sig.Length];
        for (int i = 0; i < sig.Length; i++)
        {
            var t = WebTypeOf(sig[i], true, out var why);
            if (t == null) return WebUnsupported(m, $"parameter {i + 1} ({sig[i]}{(why != null ? ": " + why : "")})");
            b.Params[i] = t;
        }
        var r = WebTypeOf(sig.ReturnType, false, out var rwhy);
        if (r == null) return WebUnsupported(m, $"the result ({sig.ReturnType}{(rwhy != null ? ": " + rwhy : "")})");
        b.Result = r;
        // (the shapes each kind takes: a receiver first, a value to set, a handle to release)
        string? shape = b.Kind switch
        {
            WebKind.Method when b.Params.Length == 0 || b.Params[0].Kind != WT.Handle => "a method's first parameter is its JSHandle self",
            WebKind.Getter when b.Params.Length != 1 || b.Params[0].Kind != WT.Handle || b.Result.Kind == WT.Void => "a getter takes its JSHandle self and returns the value",
            WebKind.Setter when b.Params.Length != 2 || b.Params[0].Kind != WT.Handle || b.Result.Kind != WT.Void => "a setter takes its JSHandle self and the value, and returns nothing",
            WebKind.StaticGetter when b.Params.Length != 0 || b.Result.Kind == WT.Void => "a static getter takes nothing and returns the value",
            WebKind.StaticSetter when b.Params.Length != 1 || b.Result.Kind != WT.Void => "a static setter takes the value and returns nothing",
            WebKind.Release when b.Params.Length != 1 || b.Params[0].Kind != WT.Handle || b.Result.Kind != WT.Void => "a release takes one JSHandle and returns nothing",
            _ when b.Identity && b.Result.Kind != WT.Handle => "Identity is for a member whose result is a JSHandle",
            _ when b.AllowShared && !b.Params.Any(p => p.Kind == WT.Span) => "AllowShared is for a member with a span or array parameter",
            _ => null,
        };
        if (shape != null) return WebUnsupported(m, shape);
        b.Field = WebField(b);
        b.Host = HostOf(b);
        if (!WebBackend.Accepts(b.Host, out var refused))
        {
            Warn(DiagnosticIds.WebBindingUnsupported, $"P/Invoke {m}: the web binding backend '{WebBackend.Name}' does not serve it ({refused}); the call throws NotSupportedException", m);
            return Thrower(m, "System", "NotSupportedException", $"The web binding backend '{WebBackend.Name}' does not serve {m}: {refused}.");
        }
        _webBindings.TryAdd(b.Field, b);
        b = _webBindings[b.Field];
        PrepareUses(b);
        if (!_webImports.TryGetValue(b.Field, out var import))
            _webImports[b.Field] = import = Module.AddImport(WebBackend.ImportModule, b.Field, $"web {b.Field}", WebImportType(b));
        return EmitWebStub(m, b, import);
    }

    /// <summary>The module's exports the binding's host code calls (HostBinding.Uses), from its crossing: the same for any glue.</summary>
    void PrepareUses(WebBinding b)
    {
        b.Uses["error"] = WebErrorExport();
        bool handles = false, strIn = false, strOut = false;
        void Value(WebType t, bool toHost)
        {
            switch (t.Kind)
            {
                case WT.Handle: handles = true; break;
                case WT.String: if (toHost) strIn = true; else strOut = true; break;
                case WT.Delegate:
                    {
                        var cb = t.Callback!;
                        b.Uses["cb" + cb.Index] = WebCallbackExport(cb);
                        b.Uses["release_ref"] = WebReleaseRefExport();
                        foreach (var p in cb.Params) Value(p, false);
                        Value(cb.Result, true);
                        if (cb.Result.Kind == WT.String) b.Uses["release_ref"] = WebReleaseRefExport();
                        break;
                    }
                case WT.Task:
                    b.Uses["resolve:" + t.Inner!.Code] = WebResolveExport(t.Inner);
                    b.Uses["reject"] = WebRejectExport();
                    Value(t.Inner, false);
                    break;
            }
        }
        foreach (var p in b.Params) Value(p, true);
        Value(b.Result, false);
        if (handles) b.Uses["thread"] = WebThreadExport();
        // (an error's message is a string made in the module)
        strOut = true;
        if (strOut) b.Uses["string"] = WebStringExport();
        _ = strIn;
    }

    readonly Dictionary<WebCallback, HostCallback> _hostCallbacks = new();

    /// <summary>The binding in the IR's terms, for the back end's host glue.</summary>
    HostBinding HostOf(WebBinding b) => new()
    {
        Name = b.Method.ToString()!, Entry = b.Entry, Kind = (HostKind)(int)b.Kind, Identity = b.Identity, AllowShared = b.AllowShared,
        Body = b.Body, ParamNames = b.ParamNames, Params = HostOf(b.Params), Result = HostOf(b.Result), Field = b.Field,
    };

    HostType HostOf(WebType t) => new((HostValue)(int)t.Kind, t.Letter)
    {
        IsArray = t.IsArray, IsReadOnly = t.IsReadOnly, Inner = t.Inner is { } i ? HostOf(i) : null,
        Callback = t.Callback is { } cb ? HostOf(cb) : null,
    };

    HostType[] HostOf(WebType[] ts)
    {
        var r = new HostType[ts.Length];
        for (int i = 0; i < ts.Length; i++) r[i] = HostOf(ts[i]);
        return r;
    }

    HostCallback HostOf(WebCallback cb)
    {
        if (_hostCallbacks.TryGetValue(cb, out var h)) return h;
        h = new HostCallback { Name = cb.Delegate.ToString()!, Params = [], Result = null!, Index = cb.Index, Export = cb.Export };
        _hostCallbacks[cb] = h;
        h.Params = HostOf(cb.Params);
        h.Result = HostOf(cb.Result);
        return h;
    }

    LowFunction WebUnsupported(MethodDesc m, string what)
    {
        Warn(DiagnosticIds.WebBindingUnsupported, $"P/Invoke {m}: il2native does not bind {what}; the call throws NotSupportedException", m);
        return Thrower(m, "System", "NotSupportedException", $"il2native does not bind {what} ({m}).");
    }

    // ------------------------------------------------------------------ the plan

    static bool IsInterop(TypeDesc t, string name) => t is MetadataType mt && mt.GetName() == name && mt.GetNamespace() == InteropNs;

    /// <summary>The span element codes: the host's typed array of each number type.</summary>
    static char? SpanElement(TypeDesc e) => e.Category switch
    {
        TypeFlags.SByte => 'a', TypeFlags.Byte => 'A', TypeFlags.Int16 => 's', TypeFlags.UInt16 => 'S', TypeFlags.Int32 or TypeFlags.IntPtr => 'i',
        TypeFlags.UInt32 or TypeFlags.UIntPtr => 'I', TypeFlags.Int64 => 'l', TypeFlags.UInt64 => 'L', TypeFlags.Single => 'f', TypeFlags.Double => 'd',
        _ => null,
    };

    WebType? WebTypeOf(TypeDesc t, bool isParam, out string? why, bool inCallback = false)
    {
        why = null;
        switch (t.Category)
        {
            case TypeFlags.Void: return new WebType(WT.Void, t, 'v');
            case TypeFlags.Boolean: return new WebType(WT.Bool, t, 'b');
            case TypeFlags.SByte: case TypeFlags.Byte: case TypeFlags.Int16: case TypeFlags.UInt16: case TypeFlags.Int32: case TypeFlags.IntPtr:
                return new WebType(WT.I32, t, 'i');
            case TypeFlags.UInt32: case TypeFlags.UIntPtr: return new WebType(WT.I32, t, 'u');
            case TypeFlags.Int64: return new WebType(WT.I64, t, 'j');
            case TypeFlags.UInt64: return new WebType(WT.I64, t, 'k');
            case TypeFlags.Single: return new WebType(WT.F32, t, 'f');
            case TypeFlags.Double: return new WebType(WT.F64, t, 'd');
            case TypeFlags.Enum: return WebTypeOf(t.UnderlyingType, isParam, out why, inCallback) is { } u ? u with { Type = t } : null;
            case TypeFlags.Class when t.IsString: return new WebType(WT.String, t, 's');
            case TypeFlags.SzArray when isParam && !inCallback && SpanElement(((ArrayType)t).ElementType) is char ae:
                return new WebType(WT.Span, t, ae) { IsArray = true };
            case TypeFlags.ValueType when IsInterop(t, "JSHandle"):
                if (SingleScalar(t) is not { Category: TypeFlags.Int32 }) { why = "a JSHandle is a struct of one int"; return null; }
                return new WebType(WT.Handle, t, 'h');
            case TypeFlags.ValueType when isParam && !inCallback && t is MetadataType { Name: var _ } st && st.GetNamespace() == "System" && st.GetName() is "Span`1" or "ReadOnlySpan`1"
                && st.Module == _ctx.SystemModule && SpanElement(st.Instantiation[0]) is char se:
                return new WebType(WT.Span, t, se) { IsReadOnly = st.GetName() == "ReadOnlySpan`1" };
            case TypeFlags.Class when t.IsDelegate && isParam && !inCallback:
                {
                    var cb = WebCallbackOf(t, out why);
                    return cb == null ? null : new WebType(WT.Delegate, t, 'c') { Callback = cb };
                }
            case TypeFlags.Class when !isParam && !inCallback && t is MetadataType { Name: var _ } tt && tt.GetNamespace() == "System.Threading.Tasks" && tt.Module == _ctx.SystemModule
                && (tt.GetName() == "Task" && !tt.HasInstantiation || tt.GetName() == "Task`1"):
                {
                    WebType inner = new(WT.Void, _ctx.GetWellKnownType(WellKnownType.Void), 'v');
                    if (tt.HasInstantiation)
                    {
                        var it = WebTypeOf(tt.Instantiation[0], false, out why, inCallback: true);
                        if (it == null || it.Kind == WT.Void) { why = $"a task's result {tt.Instantiation[0]}{(why != null ? ": " + why : "")}"; return null; }
                        inner = it;
                    }
                    return new WebType(WT.Task, t, 't') { Inner = inner };
                }
            default:
                return null;
        }
    }

    WebCallback? WebCallbackOf(TypeDesc dt, out string? why)
    {
        why = null;
        if (_webCallbacks.TryGetValue(dt, out var cb)) return cb;
        var inv = DelegateInvokeOf(dt);
        var ps = new WebType[inv.Signature.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            var p = WebTypeOf(inv.Signature[i], true, out var w, inCallback: true);
            if (p == null) { why = $"the delegate's parameter {i + 1} ({inv.Signature[i]}{(w != null ? ": " + w : "")})"; return null; }
            ps[i] = p;
        }
        var r = WebTypeOf(inv.Signature.ReturnType, false, out var rw, inCallback: true);
        if (r == null) { why = $"the delegate's result ({inv.Signature.ReturnType}{(rw != null ? ": " + rw : "")})"; return null; }
        cb = new WebCallback { Delegate = dt, Invoke = inv, Params = ps, Result = r, Index = _webCallbacks.Count };
        cb.Export = "il2native_web_cb" + cb.Index;
        _webCallbacks[dt] = cb;
        return cb;
    }

    /// <summary>The import's field: entry, kind and plan (unique per marshalling shape; a delegate by its export).</summary>
    static string WebField(WebBinding b)
    {
        var sb = new StringBuilder(b.Entry).Append('/');
        sb.Append(b.Kind switch
        {
            WebKind.Method => "m", WebKind.Getter => "g", WebKind.Setter => "s", WebKind.Constructor => "c", WebKind.StaticMethod => "M",
            WebKind.StaticGetter => "G", WebKind.StaticSetter => "S", WebKind.Release => "r", _ => "js",
        });
        if (b.Identity) sb.Append('!');
        if (b.AllowShared) sb.Append('~');
        sb.Append('/');
        foreach (var p in b.Params) sb.Append(p.Code);
        sb.Append(b.Result.Code);
        if (b.Body != null)
        {
            uint h = 2166136261;
            foreach (var ch in b.Body) { h ^= ch; h *= 16777619; }
            sb.Append('/').Append(h.ToString("x8"));
        }
        return sb.ToString();
    }

    /// <summary>The import's wasm type: each parameter's crossing, then the result's.</summary>
    static LowSig WebImportType(WebBinding b)
    {
        var ps = new List<VK>();
        foreach (var p in b.Params) ps.AddRange(p.Crossing);
        return new LowSig(ps.ToArray(), b.Result.Kind == WT.Void ? [] : b.Result.Crossing);
    }

    // ------------------------------------------------------------------ the stub

    int SpanField(TypeDesc span, string name) => IlContext.FieldOffset(((MetadataType)span).GetField(Encoding.UTF8.GetBytes(name))!);

    LowFunction EmitWebStub(MethodDesc m, WebBinding b, LowFunction import)
    {
        var f = Module.AddFunction("web " + m, Sig(m));
        var e = new LowBuilder(f);
        int n = m.Signature.Length;
        for (int i = 0; i < n; i++)
        {
            var p = b.Params[i];
            switch (p.Kind)
            {
                case WT.Handle: e.Get(i); e.Load(LOp.I32Load); break; // (the struct's address: its one int)
                case WT.Span when p.IsArray:
                    {
                        // (the data's address and the length; null is (0, 0))
                        e.Get(i); e.I32(ArrayDataOffset((ArrayType)p.Type)); e.Op(LOp.I32Add); e.I32(0); e.Get(i); e.Select();
                        e.Get(i); e.If(VK.I32); e.Get(i); e.Load(LOp.I32Load, IlContext.ObjectHeader); e.Else(); e.I32(0); e.End();
                        break;
                    }
                case WT.Span:
                    e.Get(i); e.Load(LOp.I32Load, SpanField(p.Type, "_reference"));
                    e.Get(i); e.Load(LOp.I32Load, SpanField(p.Type, "_length"));
                    break;
                case WT.Delegate: e.Get(i); e.Call(Rt.Retain); break; // (kept for the host until it lets go: il2native_web_release_ref)
                default: e.Get(i); break;
            }
        }
        e.Call(import);
        switch (b.Result.Kind)
        {
            case WT.Bool: e.I32(0); e.Op(LOp.I32Ne); break;
            case WT.Handle:
                {
                    // (a struct result: the caller's buffer, the last parameter)
                    int v = e.AddLocal(VK.I32);
                    e.Set(v); e.Get(n); e.Get(v); e.Store(LOp.I32Store);
                    break;
                }
            case WT.Task: e.Call(FunctionFor(WebTrack(b.Result.Inner!))); break;
        }
        return f;
    }

    MethodDesc WebRuntime(string name, int arity, bool generic)
    {
        var t = _ctx.SystemModule.GetType("Il2Native.Runtime"u8, "WebBinding"u8, throwIfNotFound: true)!;
        var r = t.GetMethods().First(x => x.GetName() == name && x.Signature.Length == arity && x.HasInstantiation == generic);
        CoreIndirect(r); // (the rounds' MarkIndirect, and the dataflow engine's runtime helper)
        return r;
    }

    MethodDesc WebTrack(WebType inner) => inner.Kind == WT.Void ? WebRuntime("Track", 1, false) : WebRuntime("Track", 1, true).MakeInstantiatedMethod(inner.Type);

    // ------------------------------------------------------------------ the exports the host code calls

    /// <summary>An export wrapped as [UnmanagedCallersOnly] ones are (Exports.cs): an exception is reported, the result is 0.</summary>
    LowFunction WebExport(string name, LowSig type, Action<LowBuilder> body)
    {
        if (_webExports.TryGetValue(name, out var have)) return have;
        var inner = Module.AddFunction("web export body " + name, type);
        _webExports[name] = inner;
        body(new LowBuilder(inner));
        ExportWrapped(name, inner);
        return inner;
    }

    /// <summary>il2native_web_string(length) -> a new string (owned by the host until it gives it to the module).</summary>
    internal string WebStringExport() { WebExport("il2native_web_string", new LowSig([VK.I32], [VK.I32]), e => { e.Get(0); e.Call(FunctionFor(WebRuntime("NewString", 1, false))); }); return "il2native_web_string"; }

    /// <summary>il2native_web_release_ref(object): lets go of a reference the host held.</summary>
    internal string WebReleaseRefExport() { WebExport("il2native_web_release_ref", new LowSig([VK.I32], []), e => { e.Get(0); e.Call(Rt.Release); }); return "il2native_web_release_ref"; }

    /// <summary>il2native_web_thread() -> the current thread's id.</summary>
    internal string WebThreadExport() { WebExport("il2native_web_thread", new LowSig([], [VK.I32]), e => e.Call(FunctionFor(WebRuntime("ThreadId", 0, false)))); return "il2native_web_thread"; }

    /// <summary>il2native_web_error(kind, message) -> an exception (owned) for the host to throw with the module's tag:
    /// kind 0 InvalidOperationException, 1 Il2Native.Interop.JSException (System.Exception when the program has none).
    /// The message, a string the host made, is let go.</summary>
    internal string WebErrorExport()
    {
        ExceptionTag.Export ??= "il2native_exception";
        WebExport("il2native_web_error", new LowSig([VK.I32, VK.I32], [VK.I32]), e =>
        {
            var invalid = (MetadataType)_ctx.SystemModule.GetType("System"u8, "InvalidOperationException"u8);
            var js = WebProgramType(InteropNs, "JSException") ?? (MetadataType)_ctx.SystemModule.GetType("System"u8, "Exception"u8);
            int ex = e.AddLocal(VK.I32);
            e.Get(0);
            e.If();
            NewException(e, js, ex);
            e.Else();
            NewException(e, invalid, ex);
            e.End();
            e.Get(1); e.Call(Rt.Release);
            e.Get(ex);
        });
        return "il2native_web_error";
    }

    void NewException(LowBuilder e, MetadataType t, int ex)
    {
        var ctor = t.GetMethods().First(x => x.IsConstructor && x.Signature.Length == 1 && x.Signature[0].IsString);
        Constructed(t);
        e.I32(IlContext.InstanceSize(t)); e.Tid(TypeId(t)); e.Call(Rt.AllocObject); e.Set(ex);
        e.Get(ex); e.Get(1); e.Call(FunctionFor(ctor));
    }

    /// <summary>A type of the program by name: the main assembly's, then the other assemblies' in their order.</summary>
    MetadataType? WebProgramType(string ns, string name)
    {
        foreach (var mod in new[] { ProgramModule }.Concat(ExportModules))
            if (mod?.GetType(Encoding.UTF8.GetBytes(ns), Encoding.UTF8.GetBytes(name), throwIfNotFound: false) is MetadataType t) return t;
        return null;
    }

    /// <summary>il2native_web_reject(id, exception): the promise's task faults; the exception (the host's) is let go.</summary>
    internal string WebRejectExport()
    {
        WebErrorExport();
        WebExport("il2native_web_reject", new LowSig([VK.I32, VK.I32], []), e =>
        {
            var tryEnd = e.Block();
            var caught = e.Block(VK.I32);
            e.TryTable(null, (0, ExceptionTag, caught));
            e.Get(0); e.Get(1); e.Call(FunctionFor(WebRuntime("Reject", 2, false)));
            e.Br(tryEnd);
            e.End();
            e.Unreachable();
            e.End();
            int x = e.AddLocal(VK.I32);
            e.Set(x); e.Get(1); e.Call(Rt.Release); e.Get(x); e.Throw(ExceptionTag);
            e.End();
            e.Get(1); e.Call(Rt.Release);
        });
        return "il2native_web_reject";
    }

    readonly Dictionary<string, string> _webResolve = new(StringComparer.Ordinal);

    /// <summary>il2native_web_resolve&lt;n&gt;(id[, value]): the promise's task completes with the value (one export per result type).</summary>
    internal string WebResolveExport(WebType inner)
    {
        var key = inner.Kind == WT.Void ? "void" : inner.Type.ToString()!;
        if (_webResolve.TryGetValue(key, out var have)) return have;
        var name = "il2native_web_resolve" + _webResolve.Count;
        _webResolve[key] = name;
        var target = inner.Kind == WT.Void ? WebRuntime("Resolve", 1, false) : WebRuntime("Resolve", 2, true).MakeInstantiatedMethod(inner.Type);
        WebExport(name, new LowSig([VK.I32, .. inner.Kind == WT.Void ? Array.Empty<VK>() : inner.Crossing], []), e =>
        {
            int v = inner.Kind != WT.Void ? WebArgIn(e, inner, 1) : -1;
            WebGuarded(e, () => { e.Get(0); if (v >= 0) e.Get(v); e.Call(FunctionFor(target)); }, () => { if (inner.Kind == WT.String) { e.Get(1); e.Call(Rt.Release); } }, null);
            WebRestoreStack(e);
        });
        return name;
    }

    int _webSavedSp = -1;

    /// <summary>A host value (the parameter `local`) as the managed argument it is, in a local: a handle in a struct on
    /// the module's stack (the call takes its address), a bool made 0 or 1, anything else as it is (a string the host
    /// made stays owned by the caller, which releases it after the call).</summary>
    int WebArgIn(LowBuilder e, WebType t, int local)
    {
        if (t.Kind == WT.Handle)
        {
            int at = WebStackSlot(e, 16);
            e.Get(at); e.Get(local); e.Store(LOp.I32Store);
            return at;
        }
        if (t.Kind == WT.Bool) { int b = e.AddLocal(VK.I32); e.Get(local); e.I32(0); e.Op(LOp.I32Ne); e.Set(b); return b; }
        return local;
    }

    /// <summary>size bytes on the module's stack (the stack pointer saved first, put back by WebRestoreStack); a local with the address.</summary>
    int WebStackSlot(LowBuilder e, int size)
    {
        if (_webSavedSp < 0 || _webSavedSpFn != e.Fn) { _webSavedSp = e.AddLocal(VK.I32); _webSavedSpFn = e.Fn; e.GGet(StackPointer); e.Set(_webSavedSp); }
        int at = e.AddLocal(VK.I32);
        e.GGet(StackPointer); e.I32((size + 15) / 16 * 16); e.Op(LOp.I32Sub); e.Tee(at); e.GSet(StackPointer);
        return at;
    }

    LowFunction? _webSavedSpFn;

    void WebRestoreStack(LowBuilder e)
    {
        if (_webSavedSp >= 0 && _webSavedSpFn == e.Fn) { e.Get(_webSavedSp); e.GSet(StackPointer); }
        _webSavedSp = -1; _webSavedSpFn = null;
    }

    /// <summary>call(), with after() run whether it returns or throws (an exception goes on); result: the call's result's type.</summary>
    void WebGuarded(LowBuilder e, Action call, Action after, VK? result)
    {
        int r = result is { } rt ? e.AddLocal(rt) : -1;
        var done = e.Block();
        var caught = e.Block(VK.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        call();
        if (r >= 0) e.Set(r);
        e.Br(done);
        e.End();
        e.Unreachable();
        e.End();
        int x = e.AddLocal(VK.I32);
        e.Set(x);
        after();
        if (_webSavedSp >= 0 && _webSavedSpFn == e.Fn) { e.Get(_webSavedSp); e.GSet(StackPointer); }
        e.Get(x); e.Throw(ExceptionTag);
        e.End();
        after();
        if (r >= 0) e.Get(r);
    }

    /// <summary>il2native_web_cb&lt;n&gt;(delegate, args...) -> result: a delegate called by the host. Handles given are the
    /// callee's; strings the host made are released after the call; a string result is owned by the host (it releases it).</summary>
    internal string WebCallbackExport(WebCallback cb)
    {
        var ps = new List<VK> { VK.I32 };
        foreach (var p in cb.Params) ps.AddRange(p.Crossing);
        var type = new LowSig(ps.ToArray(), cb.Result.Kind == WT.Void ? [] : cb.Result.Crossing);
        WebExport(cb.Export, type, e =>
        {
            var invoke = FunctionFor(cb.Invoke);
            var strings = new List<int>();
            var args = new List<int>();
            for (int i = 0; i < cb.Params.Length; i++)
            {
                args.Add(WebArgIn(e, cb.Params[i], i + 1));
                if (cb.Params[i].Kind == WT.String) strings.Add(i + 1);
            }
            int buffer = cb.Result.Kind == WT.Handle ? WebStackSlot(e, 16) : -1;
            VK? rt = cb.Result.Kind is WT.Void or WT.Handle ? null : cb.Result.Crossing[0];
            WebGuarded(e, () => { e.Get(0); foreach (var a in args) e.Get(a); if (buffer >= 0) e.Get(buffer); e.Call(invoke); },
                () => { foreach (var s in strings) { e.Get(s); e.Call(Rt.Release); } }, rt);
            if (cb.Result.Kind == WT.Handle) { e.Get(buffer); e.Load(LOp.I32Load); }
            if (cb.Result.Kind == WT.Bool) { e.I32(0); e.Op(LOp.I32Ne); }
            if (_webSavedSp >= 0 && _webSavedSpFn == e.Fn)
            {
                int keep = rt is { } k ? e.AddLocal(k) : cb.Result.Kind == WT.Handle ? e.AddLocal(VK.I32) : -1;
                if (keep >= 0) e.Set(keep);
                WebRestoreStack(e);
                if (keep >= 0) e.Get(keep);
            }
        });
        return cb.Export;
    }

    /// <summary>The host files of the final round's bindings, written by the backend (after lowering, before the sections).</summary>
    void AddWebBindingFiles()
    {
        _webOutput.Files.Clear();
        _webOutput.Modules.Clear();
        if (_webBindings.Count == 0) return;
        var layout = new HostLayout(StringCharsOffsetWeb, StringLengthOffsetWeb);
        foreach (var (module, file, content) in WebBackend.HostFiles(_webBindings.Values.OrderBy(b => b.Field, StringComparer.Ordinal).Select(b => b.Host).ToList(), layout))
        {
            _webOutput.Files.Add((file, content));
            _webOutput.Modules.Add((module, file));
        }
    }

    int StringCharsOffsetWeb => IlContext.FieldOffset(((MetadataType)_ctx.GetWellKnownType(WellKnownType.String)).GetField("_firstChar"u8)!);
    int StringLengthOffsetWeb => IlContext.FieldOffset(((MetadataType)_ctx.GetWellKnownType(WellKnownType.String)).GetField("_stringLength"u8)!);
}

/// <summary>The member kinds (Il2Native.Interop.WebMemberKind's values), and a [JSBody] import.</summary>
internal enum WebKind { Method = 0, Getter = 1, Setter = 2, Constructor = 3, StaticMethod = 4, StaticGetter = 5, StaticSetter = 6, Release = 7, Body = 100 }

/// <summary>How a value crosses.</summary>
internal enum WT { Void, I32, I64, F32, F64, Bool, String, Handle, Span, Delegate, Task }

/// <summary>A marshalled type: its kind, the C# type, its code in the plan (a span's: its element's).</summary>
internal sealed record WebType(WT Kind, TypeDesc Type, char Letter)
{
    public bool IsArray { get; init; }
    /// <summary>A ReadOnlySpan: the host does not write it (a copy need not go back).</summary>
    public bool IsReadOnly { get; init; }
    public WebType? Inner { get; init; }
    public WebCallback? Callback { get; init; }

    public string Code => Kind switch
    {
        WT.Span => (IsReadOnly ? "{" : "[") + Letter, // (a read-only span is its own binding: the host does not write it back)
        WT.Task => "t" + Inner!.Code,
        WT.Delegate => "c" + Callback!.Index + "(" + string.Concat(Callback.Params.Select(p => p.Code)) + ")" + Callback.Result.Code,
        _ => Letter.ToString(),
    };

    /// <summary>The wasm values it crosses as.</summary>
    public VK[] Crossing => Kind switch
    {
        WT.Void => [],
        WT.I64 => [VK.I64],
        WT.F32 => [VK.F32],
        WT.F64 => [VK.F64],
        WT.Span => [VK.I32, VK.I32],
        _ => [VK.I32],
    };
}

/// <summary>A delegate type the host calls back: its export.</summary>
internal sealed class WebCallback
{
    public required TypeDesc Delegate;
    public required MethodDesc Invoke;
    public required WebType[] Params;
    public required WebType Result;
    public int Index;
    public string Export = "";
}

/// <summary>A binding: one member's identity, signature and plan.</summary>
internal sealed class WebBinding
{
    public required MethodDesc Method;
    public required string Entry;
    public WebKind Kind;
    public bool Identity;
    /// <summary>WebMember(AllowShared = true): spans cross as views even over shared memory (no copy).</summary>
    public bool AllowShared;
    public string? Body;
    public string[] ParamNames = [];
    public WebType[] Params = [];
    public WebType Result = null!;
    public string Field = "";
    /// <summary>The binding in the IR's terms (HostBindings.cs), for the back end's host glue.</summary>
    public HostBinding Host = null!;
    /// <summary>The exports the host code of this binding calls (PrepareUses).</summary>
    public SortedDictionary<string, string> Uses => Host.Uses;

    /// <summary>The interface (the entry before its last dot) and the member (after it).</summary>
    public string Interface => Entry.LastIndexOf('.') is int d and >= 0 ? Entry[..d] : Entry;
    public string Member => Entry.LastIndexOf('.') is int d and >= 0 ? Entry[(d + 1)..] : Entry;
}
