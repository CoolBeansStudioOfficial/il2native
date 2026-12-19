using System.Collections.Concurrent;
using System.Collections.Immutable;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Types;

// A build owns its lexical sources. NativeAOT's EcmaMethod identity is unique
// for the module, version and token in this context; a binding of its generic
// arguments does not change the bytes or branch offsets. A rewritten or
// generated MethodIL that is not a metadata definition gets its own source.
internal sealed class DefinitionSources(TypeSystemContext context)
{
    readonly ConcurrentDictionary<EcmaMethod, Lazy<MethodSourceShape>> _sources = new();
    readonly ConcurrentDictionary<EcmaModule, ModuleSourceFacts> _modules = new();
    readonly ConcurrentDictionary<MetadataType, Lazy<TypeMemberSource>> _typeMembers = new();
    readonly ConcurrentDictionary<EcmaMethod, Lazy<EcmaModule?>> _unreferencedCodeSources = new();
    readonly ConcurrentDictionary<EcmaMethod, Lazy<ImmutableArray<SourceMemberUse>>> _memberUses = new();
    readonly ConcurrentDictionary<EcmaMethod, Lazy<ImmutableArray<SourceOperandHint>>> _operandHints = new();

    internal ImmutableArray<SourceOperandHint> ReadOperandHints(EcmaMethod method)
    {
        if (!ReferenceEquals(method.Context, context))
            throw new InvalidOperationException("A definition came from another compilation's type context.");
        return _operandHints.GetOrAdd(method, static (m, sources) => new(() =>
        {
            if (EcmaMethodIL.Create(m) is not { } il) return [];
            return SourceOperandHint.Read(il, sources.Read(il));
        }), this).Value;
    }

    internal ImmutableArray<SourceMemberUse> ReadMemberUses(EcmaMethod method)
    {
        if (!ReferenceEquals(method.Context, context))
            throw new InvalidOperationException("A definition came from another compilation's type context.");
        return _memberUses.GetOrAdd(method, static m => new(() => SourceMemberUse.Read(m))).Value;
    }

    // Lexical annotation fact only. The scanner decides whether a reachable,
    // unresolved query can consume this assembly's literal inventory.
    internal EcmaModule? ReadUnreferencedCodeSource(MethodDesc method)
    {
        if (method.GetTypicalMethodDefinition() is not EcmaMethod definition) return null;
        if (!ReferenceEquals(definition.Context, context))
            throw new InvalidOperationException("A reflection query came from another compilation's type context.");
        return _unreferencedCodeSources.GetOrAdd(definition, static m => new(() =>
        {
            const string ns = "System.Diagnostics.CodeAnalysis", attr = "RequiresUnreferencedCodeAttribute";
            if (m.HasCustomAttribute(ns, attr)) return m.Module;
            for (var owner = m.OwningType as MetadataType; owner != null; owner = owner.ContainingType)
                if (owner.GetTypeDefinition() is EcmaType ecma && ecma.HasCustomAttribute(ns, attr))
                    return m.Module;
            return null;
        })).Value;
    }

    internal TypeMemberSource ReadTypeMembers(MetadataType type)
    {
        if (!ReferenceEquals(type.Context, context))
            throw new InvalidOperationException("A reflection type came from another compilation's type context.");
        return _typeMembers.GetOrAdd(type, static t => new(() => TypeMemberSource.Read(t))).Value;
    }

    internal ModuleSourceFacts ReadModule(EcmaModule module)
    {
        if (!ReferenceEquals(module.Context, context))
            throw new InvalidOperationException("A module came from another compilation's type context.");
        return _modules.GetOrAdd(module, static m => new ModuleSourceFacts(m));
    }

    internal MethodSourceShape Read(MethodIL method)
    {
        var definition = method switch
        {
            EcmaMethodIL ecma => ecma,
            InstantiatedMethodIL bound => bound.GetMethodILDefinition() as EcmaMethodIL,
            _ => null,
        };
        if (definition == null) return MethodSourceShape.Read(method);
        var owner = definition.OwningMethod;
        if (!ReferenceEquals(owner.Context, context))
            throw new InvalidOperationException("A definition came from another compilation's type context.");
        // GetOrAdd can construct several lazies, but only the published one
        // reads the IL. Independent definitions still decode concurrently.
        return _sources.GetOrAdd(owner, static (_, body) =>
            new Lazy<MethodSourceShape>(() => MethodSourceShape.Read(body)), definition).Value;
    }

    internal int Count => _sources.Count;

    internal void Clear()
    {
        _sources.Clear();
        _modules.Clear();
        _typeMembers.Clear();
        _unreferencedCodeSources.Clear();
        _memberUses.Clear();
        _operandHints.Clear();
    }
}
