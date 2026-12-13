#nullable enable
using Internal.TypeSystem;

// The node kinds of the whole-program dependency graph, after NativeAOT's
// DependencyAnalysisFramework (dotnet/runtime src/coreclr/tools/aot/ILCompiler.DependencyAnalysisFramework; MIT,
// (c) .NET Foundation and Contributors): a node is reached only when a reached node depends on it, statically or under a
// condition. il2native's code, written to that design. Nodes are records: two nodes with the same key are the same node.
namespace Il2Native.IL.Reach.Dataflow;

/// <summary>A node of the graph. Equal keys are the same node (the engine interns them and gives each an id in the order
/// it was first marked, which is deterministic because the engine's order is).</summary>
public abstract record DepNode;

/// <summary>A method's body is reached: it is imported, and lowering lowers it.</summary>
public sealed record MethodNode(MethodDesc Method) : DepNode { public override string ToString() => "method " + Method; }

/// <summary>Objects of a type exist (newobj, a box, an array, the runtime's own allocations, a preinitialized static's).</summary>
public sealed record ConstructedNode(TypeDesc Type) : DepNode { public override string ToString() => "constructed " + Type; }

/// <summary>A virtual or interface slot is called by reached code (its implementations over the constructed types follow).</summary>
public sealed record SlotUseNode(MethodDesc Slot) : DepNode { public override string ToString() => "slot " + Slot; }

/// <summary>A slot's implementations over the constructed types are known to the facts (its 'i' cell), but nothing is called
/// through it: a call a fact-guarded rule replaced (MethodSource, the replaced slots). The implementations are not marked by it.</summary>
public sealed record SlotSetNode(MethodDesc Slot) : DepNode { public override string ToString() => "slot set " + Slot; }

/// <summary>A generic virtual method is called with an instantiation (NativeAOT's GVMDependenciesNode).</summary>
public sealed record GvmUseNode(MethodDesc Slot, Instantiation Inst) : DepNode
{
    public bool Equals(GvmUseNode? o) => o is not null && Slot == o.Slot && Inst.Equals(o.Inst);
    public override int GetHashCode() => System.HashCode.Combine(Slot, Inst.GetHashCode());
    public override string ToString() => "gvm " + Slot + "<" + Inst + ">";
}

/// <summary>A type's static constructor may run (a static access, unless the compiler runs it at compile time).</summary>
public sealed record InitNode(TypeDesc Type) : DepNode { public override string ToString() => "init " + Type; }

/// <summary>The members of a type that reflection can reach (ILLink's ReflectionMarker: DAM, GetMethod("name"), Activator).</summary>
public sealed record ReflectedNode(TypeDesc Type, int Members, string? Name = null) : DepNode { public override string ToString() => $"reflected {Type} {Members:x}{(Name != null ? " " + Name : "")}"; }

/// <summary>The kinds of code lowering generates.</summary>
public enum GenKind : byte
{
    Dispatch, Destroy, Retain, Release, Copy, DelegateInvoke, ReverseThunk, ReflectionRecord, Attribute, Marshal,
    Statics, Export, UnsafeAccessor, FrameMethod,
    // (generic code: an exact instantiation's dictionary, a universal-canonical descriptor and adapter)
    Dictionary, UnivDescriptor, UnivAdapter,
    // (a cast or type test of a type: lowering's rt.isinst, which gives the type an id where shared code can make instances, IlCompiler.NoteTypeTest)
    TypeTest,
    // (ME-A.4, lowering's generators as nodes (Lower/GeneratorNeeds.cs): the program has the Type object of a type; Activator can make a
    // type; the array of a type is made for reflection; a type's marshalling record; a delegate type's object-array and dynamic thunks; an
    // interface a dynamic cast can answer with; a summary's fact about a type (a DynamicMethod's type, an array creator's element, a
    // marshalling call's type, an attribute query's target and type, a delegate's method); a template (or a definition with one); an array
    // rank reflection can make; a type of the box-from-id closure; a type whose attributes are kept; a method a record lists as made)
    TypeObject, Activated, ArrayOf, MarshalRecord, ObjectArrayThunk, DynamicThunk, DynamicImplementation,
    EmitType, ArrayElement, MarshalTarget, AttributeTarget, AttributeQueryType, DelegateMethod,
    TemplateDefinition, ArrayRank, BoxFromIdClosure, AttributesKept, MadeMethod,
    // (a frame's method's record (FrameMethod, Key: its definition, Lower/FrameMethods.cs FrameQuery); a hidden method a marked throw notes (ThrowSite))
    ThrowSite,
}

/// <summary>A custom attribute lowering makes a factory for (Lower/Assemblies.cs AttributeFactory): of an assembly (Owner: its module) or
/// of a type (Owner: the type), by its handle in the owner's metadata.</summary>
public sealed record AttributeNode(object Owner, System.Reflection.Metadata.CustomAttributeHandle Handle) : DepNode
{
    public override string ToString() => "attribute " + System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken((System.Reflection.Metadata.EntityHandle)Handle).ToString("x") + " of " + Owner;
}

/// <summary>A part lowering generates (keyed by a type, a method or a signature).</summary>
public sealed record GeneratedNode(GenKind Kind, object Key) : DepNode { public override string ToString() => "gen " + Kind + " " + Key; }

/// <summary>A runtime helper lowering calls (Il2Native.Runtime.*, rt.*), named by the method that implements it.</summary>
public sealed record RuntimeHelperNode(MethodDesc Helper) : DepNode { public override string ToString() => "helper " + Helper; }

/// <summary>A root: what code outside the program calls (the entry, exports, plugin roots, the runtime's entry points).</summary>
public sealed record RootNode(string Name) : DepNode { public override string ToString() => "root " + Name; }

/// <summary>A node keyed by text alone: plugin parts, and the engine's own checks.</summary>
public sealed record KeyNode(string Key) : DepNode { public override string ToString() => Key; }
