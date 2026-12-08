#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Il2Native.IL.Plugins;

// Changing the program: hooks at operations, values intercepted, sources added (and exported), clones with imports
// suppressed, exports of existing methods. Everything is applied to the compile that follows the plugins (PluginState).
public sealed partial class PluginContext
{
    TypeDesc Int32 => _ctx.GetWellKnownType(WellKnownType.Int32);
    TypeDesc Boolean => _ctx.GetWellKnownType(WellKnownType.Boolean);
    TypeDesc Object => _ctx.GetWellKnownType(WellKnownType.Object);

    static void CheckHook(MethodDesc hook)
    {
        if (!hook.Signature.IsStatic || hook.HasInstantiation || hook.OwningType.HasInstantiation)
            throw new ArgumentException($"a hook is a static, non-generic method of a non-generic type: {hook}");
    }

    bool Is(TypeDesc t, WellKnownType w) => t == _ctx.GetWellKnownType(w);

    void CheckSite(MethodDesc m, Node op)
    {
        if (BodyOf(m) is not { } b || !b.Blocks.Contains(op.Block)) throw new ArgumentException($"{op} is not an operation of {m}'s body as this context gives it");
    }

    /// <summary>Calls <paramref name="hook"/> (static, taking () or (int tag)) right before an operation runs (each
    /// time it does).</summary>
    public void InstrumentBefore(MethodDesc m, Node op, MethodDesc hook, int tag = 0) => Statement(m, op, hook, tag, HookKind.Before);

    /// <summary>Calls <paramref name="hook"/> (static, taking () or (int tag)) right after an operation runs; an
    /// operation that ends its block (a branch, a return, a throw) is refused.</summary>
    public void InstrumentAfter(MethodDesc m, Node op, MethodDesc hook, int tag = 0)
    {
        if (op.IsTerminator) throw new ArgumentException($"{op.Op} ends its block: nothing runs after it there (InstrumentBefore it, or after what it reaches)");
        Statement(m, op, hook, tag, HookKind.After);
    }

    void Statement(MethodDesc m, Node op, MethodDesc hook, int tag, HookKind kind)
    {
        CheckHook(hook); CheckSite(m, op);
        var sig = hook.Signature;
        var args = sig.Length switch
        {
            0 => Array.Empty<Func<Node, Body, Node?>>(),
            1 when Is(sig[0], WellKnownType.Int32) => [HookArgs.Int(tag, Int32)],
            _ => throw new ArgumentException($"a statement hook takes () or (int tag): {hook}"),
        };
        _state.Add(m, new HookSpec(SiteKey.Of(BodyOf(m)!, op), kind, hook, args));
    }

    /// <summary>Calls <paramref name="hook"/> at one write of a field (stfld, stsfld), before or after it. The hook is
    /// static and takes (), (int tag), (object receiver) or (object receiver, int tag): the receiver is the object
    /// written (null for a static field or a struct's).</summary>
    public void InstrumentWrite(MemberAccess write, MethodDesc hook, int tag = 0, InstrumentPoint point = InstrumentPoint.After)
    {
        if (write.Kind != AccessKind.Write || write.IsEntry) throw new ArgumentException("InstrumentWrite is for a field's own write (InstrumentEntryWrite for an entry's)");
        InstrumentWrite(write.Method, write.Operation, hook, tag, point);
    }

    public void InstrumentWrite(MethodDesc m, Node write, MethodDesc hook, int tag = 0, InstrumentPoint point = InstrumentPoint.After)
    {
        CheckHook(hook); CheckSite(m, write);
        if (write.Op is not (Opc.StFld or Opc.StSFld)) throw new ArgumentException($"{write.Op} is not a field's write");
        var sig = hook.Signature;
        Func<Node, Body, Node?> recv = write.Op == Opc.StFld ? HookArgs.Path((n, _) => n.A[0], Object) : HookArgs.Null(Object);
        var args = sig.Length switch
        {
            0 => Array.Empty<Func<Node, Body, Node?>>(),
            1 when Is(sig[0], WellKnownType.Int32) => [HookArgs.Int(tag, Int32)],
            1 when sig[0].IsObject => [recv],
            2 when sig[0].IsObject && Is(sig[1], WellKnownType.Int32) => [recv, HookArgs.Int(tag, Int32)],
            _ => throw new ArgumentException($"a write hook takes (), (int tag), (object receiver) or (object receiver, int tag): {hook}"),
        };
        _state.Add(m, new HookSpec(SiteKey.Of(BodyOf(m)!, write), point == InstrumentPoint.After ? HookKind.After : HookKind.Before, hook, args));
    }

    /// <summary>Calls <paramref name="hook"/> after one entry write (an access with <see cref="MemberAccess.IsEntry"/>,
    /// a write, <see cref="MemberAccess.Instrumentable"/>). The hook is static and takes (), (int tag), (object
    /// receiver), (object receiver, int tag) or (object receiver, TKey key, bool keyed, int tag): the receiver is the
    /// object whose field holds the collection (null for a static field), the key the entry the access names (the
    /// value the program computed) and keyed false where it names none (the key is then its default). TKey is the
    /// key's type: a reference type or a primitive.</summary>
    public void InstrumentEntryWrite(MemberAccess access, MethodDesc hook, int tag = 0)
    {
        CheckHook(hook);
        if (!access.IsEntry || access.Kind != AccessKind.Write || !access.Instrumentable) throw new ArgumentException("InstrumentEntryWrite is for an instrumentable entry write");
        var m = access.Method; var op = access.Operation;
        CheckSite(m, op);
        var sig = hook.Signature;
        // (the receiver is found again in the body being compiled: the nodes of the analysis copy are not its nodes)
        var recv = HookArgs.Path((at, body) => ResolveCollection(HookArgs.DefUseOf(body), at.A[0]) is { } r ? r.Receiver : null, Object);
        var args = new List<Func<Node, Body, Node?>>();
        if (sig.Length == 4)
        {
            if (!sig[0].IsObject || !Is(sig[2], WellKnownType.Boolean) || !Is(sig[3], WellKnownType.Int32)) throw new ArgumentException($"a keyed entry hook takes (object receiver, TKey key, bool keyed, int tag): {hook}");
            var kt = sig[1];
            if (Kinds.Of(kt) is VK.Struct or VK.Void) throw new ArgumentException($"a struct key is refused: {hook}");
            args.Add(recv);
            if (access.Key is { } key)
            {
                if (Kinds.Of(kt) != key.Kind && !(Kinds.Of(kt) == VK.I32 && key.Kind == VK.Ptr)) throw new ArgumentException($"the key at this site is a {key.Kind}, the hook takes {kt}");
                int keyIndex = Array.IndexOf(op.A, key);
                args.Add(HookArgs.Operand(keyIndex));
                args.Add(HookArgs.Bool(true, Boolean));
            }
            else
            {
                args.Add(Kinds.Of(kt) == VK.Ref ? HookArgs.Null(kt) : DefaultOf(kt));
                args.Add(HookArgs.Bool(false, Boolean));
            }
            args.Add(HookArgs.Int(tag, Int32));
        }
        else if (sig.Length == 0) { }
        else if (sig.Length == 1 && Is(sig[0], WellKnownType.Int32)) args.Add(HookArgs.Int(tag, Int32));
        else if (sig.Length == 1 && sig[0].IsObject) args.Add(recv);
        else if (sig.Length == 2 && sig[0].IsObject && Is(sig[1], WellKnownType.Int32)) { args.Add(recv); args.Add(HookArgs.Int(tag, Int32)); }
        else throw new ArgumentException($"an entry hook takes (), (int tag), (object receiver), (object receiver, int tag) or (object receiver, TKey key, bool keyed, int tag): {hook}");
        _state.Add(m, new HookSpec(SiteKey.Of(BodyOf(m)!, op), HookKind.After, hook, args.ToArray()));
    }

    Func<Node, Body, Node?> DefaultOf(TypeDesc t)
    {
        var k = Kinds.Of(t);
        return (at, body) =>
        {
            var c = new Node { Op = Opc.Const, Kind = k, SType = Kinds.StackOf(t), Type = t, Id = body.NextId(), ILOffset = -1, Block = at.Block };
            var code = at.Block.Code;
            code.Insert(code.FindLastIndex(x => x.Op == Opc.Arg) + 1, c);
            return c;
        };
    }

    /// <summary>The value of an operation goes through <paramref name="hook"/> each time it is computed: a static
    /// <c>T Hook(T value)</c> or <c>T Hook(T value, int tag)</c>, T the value's type (a primitive or a reference);
    /// what it returns is the value every use of the operation reads. An argument (Opc.Arg) is intercepted once, at
    /// the method's start. Several hooks on one value run in the order they were added, each on the one before's result.</summary>
    public void InterceptValue(MethodDesc m, Node value, MethodDesc hook, int tag = 0)
    {
        CheckHook(hook); CheckSite(m, value);
        if (!value.HasValue || value.Kind == VK.Struct) throw new ArgumentException($"{value.Op} has no value a hook can take (a struct's is refused)");
        var sig = hook.Signature;
        bool ok = (sig.Length == 1 || sig.Length == 2 && Is(sig[1], WellKnownType.Int32)) && Kinds.Of(sig[0]) == value.Kind && Kinds.Of(sig.ReturnType) == value.Kind
            || value.Kind == VK.Ptr && Kinds.Of(sig[0]) == VK.I32;
        if (!ok) throw new ArgumentException($"a value hook takes and returns the value's kind ({value.Kind}): {hook}");
        var args = sig.Length == 1 ? new[] { HookArgs.Self() } : [HookArgs.Self(), HookArgs.Int(tag, Int32)];
        _state.Add(m, new HookSpec(SiteKey.Of(BodyOf(m)!, value), HookKind.Value, hook, args));
    }

    /// <summary>Adds C# to the program: compiled with Roslyn against the program's assemblies, with access checks off
    /// (the generated code may name the program's private members, as il2native enforces no accessibility), into an
    /// assembly of its own that the build compiles with the program. Its [UnmanagedCallersOnly(EntryPoint = name)]
    /// methods are exported. Returns the module, to find the generated methods (as hooks: <see cref="Method"/>).
    /// A compile error is reported as an error diagnostic and returns null.</summary>
    public EcmaModule? AddSource(string code, string name = "plugin")
    {
        var asmName = $"il2native.plugin.{Sanitize(_plugin)}.{Sanitize(name)}.{_state.Modules.Count}";
        var refs = _ctx.AssemblyPaths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, optimizationLevel: OptimizationLevel.Release,
            deterministic: true, nullableContextOptions: NullableContextOptions.Disable).WithMetadataImportOptions(MetadataImportOptions.All);
        options = IgnoringAccessibility(options);
        var tree = CSharpSyntaxTree.ParseText(Microsoft.CodeAnalysis.Text.SourceText.From(code, System.Text.Encoding.UTF8), new CSharpParseOptions(LanguageVersion.Preview), path: name.EndsWith(".cs") ? name : name + ".g.cs");
        var comp = CSharpCompilation.Create(asmName, [tree], refs, options);
        // (a directory of its own for each source: two compilations in one process, the same plugin built twice, must not write over the loaded file)
        var dir = Path.Combine(Path.GetTempPath(), "il2native-plugins", Environment.ProcessId.ToString(), System.Threading.Interlocked.Increment(ref s_sourceDirs).ToString());
        Directory.CreateDirectory(dir);
        var dll = Path.Combine(dir, asmName + ".dll");
        using (var ds = File.Create(dll))
        using (var ps = File.Create(Path.ChangeExtension(dll, ".pdb")))
        {
            var r = comp.Emit(ds, ps, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb));
            var errors = r.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error && d.Id != "CS0122").ToList();
            if (!r.Success && errors.Count > 0)
            {
                foreach (var e in errors.Take(20)) Report(PluginSeverity.Error, "IL2NATIVEP01", "generated source " + name + ": " + e);
                return null;
            }
        }
        _ctx.AddAssemblies([dll]);
        var module = _ctx.Load(asmName);
        _state.Modules.Add(module);
        GeneratedSources.Add(code);
        return module;
    }

    /// <summary>The sources this plugin added, in order.</summary>
    public List<string> GeneratedSources { get; } = [];

    static int s_sourceDirs;
    static string Sanitize(string s) => new(s.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>Roslyn binds a compilation without access checks when its options say so (BinderFlags.IgnoreAccessibility,
    /// its own expression evaluator's flag): internal, set by reflection.</summary>
    static CSharpCompilationOptions IgnoringAccessibility(CSharpCompilationOptions o)
    {
        var prop = typeof(CSharpCompilationOptions).GetProperty("TopLevelBinderFlags", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (prop == null) return o;
        var flagsType = prop.PropertyType;
        var ignore = Enum.ToObject(flagsType, 1u << 22); // BinderFlags.IgnoreAccessibility
        var copy = (CSharpCompilationOptions)typeof(CSharpCompilationOptions).GetMethod("WithTopLevelBinderFlags", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.Invoke(o, [ignore])!;
        if (copy != null) return copy;
        prop.SetValue(o, ignore);
        return o;
    }

    /// <summary>A method of a module's type by the type's full name and the method's name (the one of that name, or the
    /// one with that many parameters).</summary>
    public static MethodDesc Method(EcmaModule module, string typeFullName, string method, int parameters = -1)
    {
        int dot = typeFullName.LastIndexOf('.');
        var t = (MetadataType)module.GetType(System.Text.Encoding.UTF8.GetBytes(dot < 0 ? "" : typeFullName[..dot]), System.Text.Encoding.UTF8.GetBytes(typeFullName[(dot + 1)..]));
        var ms = t.GetMethods().Where(x => x.GetName() == method && (parameters < 0 || x.Signature.Length == parameters)).ToList();
        if (ms.Count != 1) throw new ArgumentException($"{typeFullName}.{method}: {ms.Count} methods of that name");
        return ms[0];
    }

    /// <summary>Asks for the exports a host saves and restores an instance with (SPEC 11.2, docs/SNAPSHOT.md): the end of
    /// the memory in use, and parking workers at safe points. A module that no plugin asks it of is the same without them.</summary>
    public void ExportState() => _state.StateExports = true;

    /// <summary>Exports an existing static method under a name (its parameters and result WASM numbers, as an
    /// [UnmanagedCallersOnly] export's).</summary>
    public void Export(MethodDesc method, string exportName)
    {
        if (!method.Signature.IsStatic || method.HasInstantiation) throw new ArgumentException($"an export is a static, non-generic method: {method}");
        _state.Exports.Add((exportName, method));
    }

    /// <summary>Exports a copy of a static method in which every call to the given imports (methods the module imports
    /// from its host: [Il2Native.Runtime.Import] or the engine's boundary) does nothing and returns its type's default,
    /// wherever the call is made from while the copy runs (the method's own code, what it calls, virtual calls,
    /// delegates, the library). The copy shares the method's code: the export sets the clone's bit in a word of the
    /// module's memory (so a snapshot carries it), calls the method, and puts the word back, also when it throws.</summary>
    public void CloneWithSuppressedImports(MethodDesc method, IEnumerable<MethodDesc> suppressedImports, string exportName)
    {
        if (!method.Signature.IsStatic || method.HasInstantiation) throw new ArgumentException($"a clone is of a static, non-generic method: {method}");
        var set = suppressedImports.ToHashSet();
        if (_state.Clones.Count >= 31) throw new InvalidOperationException("at most 31 clones with suppressed imports");
        int bit = 1 << _state.Clones.Count;
        foreach (var i in set) _state.SuppressBits[i] = _state.SuppressBits.GetValueOrDefault(i) | bit;
        _state.Clones.Add((method, set, exportName));
    }
}
