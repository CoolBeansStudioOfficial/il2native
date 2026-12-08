// GodotAbi <GodotSharp.dll> <out.json>: the engine's side of stock GodotSharp's boundary as a module compiled by il2native
// sees it (proof 5, tests/Godot/host/godot-bridge.mjs). Stock Godot starts a game's managed code through godotsharp_game_main_init
// (the game assembly's GodotPluginsInitializer, the NativeAOT path): it hands GodotSharp a table of engine functions
// (NativeFuncs.UnmanagedCallbacks, one function pointer per field, in field order) and gets back a table of managed
// functions (Godot.Bridge.ManagedCallbacks). In a module a function pointer is an index into the module's function
// table, and a call through one is a call_indirect whose type is il2native's for the pointer's signature
// (FunctionLowering's CallI: each parameter by Kinds.Of, a struct by address, a struct result through a trailing
// buffer). This writes each table's fields in order with those wasm types, read from the assembly's metadata, so the
// host can put functions of exactly those types in the table:
//   { "unmanaged": [{ "name", "params": ["i32", ...], "results": [...] }], "managed": [...] }
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

if (args.Length != 2) { Console.Error.WriteLine("usage: GodotAbi <GodotSharp.dll> <out.json>"); return 2; }
using var pe = new PEReader(File.OpenRead(args[0]));
var md = pe.GetMetadataReader();
var provider = new WasmTypes();

TypeDefinition Find(string ns, string name, string? enclosing = null)
{
    foreach (var h in md.TypeDefinitions)
    {
        var t = md.GetTypeDefinition(h);
        if (md.GetString(t.Name) != name) continue;
        if (enclosing == null ? md.GetString(t.Namespace) == ns && !t.GetDeclaringType().IsNil
            : t.GetDeclaringType().IsNil || md.GetString(md.GetTypeDefinition(t.GetDeclaringType()).Name) != enclosing) continue;
        if (enclosing != null && md.GetString(md.GetTypeDefinition(t.GetDeclaringType()).Namespace) != ns) continue;
        return t;
    }
    foreach (var h in md.TypeDefinitions)
    {
        var t = md.GetTypeDefinition(h);
        if (enclosing == null && md.GetString(t.Name) == name && md.GetString(t.Namespace) == ns) return t;
    }
    throw new Exception($"no type {ns}.{(enclosing != null ? enclosing + "+" : "")}{name} in {args[0]}");
}

string Table(TypeDefinition t)
{
    var sb = new StringBuilder("[");
    bool first = true;
    foreach (var fh in t.GetFields())
    {
        var f = md.GetFieldDefinition(fh);
        if ((f.Attributes & System.Reflection.FieldAttributes.Static) != 0) continue;
        var type = f.DecodeSignature(provider, null);
        if (type.Fn is not { } sig) throw new Exception($"{md.GetString(t.Name)}.{md.GetString(f.Name)} is not a function pointer");
        var ps = new List<string>();
        foreach (var p in sig.ParameterTypes) ps.Add(p.Wasm);
        var rs = new List<string>();
        if (sig.ReturnType.IsStruct) ps.Add("i32");
        else if (!sig.ReturnType.IsVoid) rs.Add(sig.ReturnType.Wasm);
        sb.Append(first ? "\n  " : ",\n  ").Append($"{{ \"name\": \"{md.GetString(f.Name)}\", \"params\": [{string.Join(", ", ps.Select(x => $"\"{x}\""))}], \"results\": [{string.Join(", ", rs.Select(x => $"\"{x}\""))}] }}");
        first = false;
    }
    return sb.Append("\n ]").ToString();
}

var unmanaged = Find("Godot.NativeInterop", "UnmanagedCallbacks", "NativeFuncs");
var managed = Find("Godot.Bridge", "ManagedCallbacks");
File.WriteAllText(args[1], "{\n \"unmanaged\": " + Table(unmanaged) + ",\n \"managed\": " + Table(managed) + "\n}\n");
Console.WriteLine($"GodotAbi: {args[1]}");
return 0;

/// <summary>A type as il2native's Kinds.Of sees it: its wasm type, whether it is a struct (by address) or void, and a
/// function pointer's signature.</summary>
sealed record WT(string Wasm, bool IsStruct = false, bool IsVoid = false, MethodSignature<WT>? Fn = null);

sealed class WasmTypes : ISignatureTypeProvider<WT, object?>
{
    static readonly WT I32 = new("i32"), I64 = new("i64"), F32 = new("f32"), F64 = new("f64");
    public WT GetPrimitiveType(PrimitiveTypeCode c) => c switch
    {
        PrimitiveTypeCode.Void => new WT("", IsVoid: true),
        PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => I64,
        PrimitiveTypeCode.Single => F32,
        PrimitiveTypeCode.Double => F64,
        PrimitiveTypeCode.TypedReference => new WT("i32", IsStruct: true),
        _ => I32, // bool, char, the small and 32-bit integers, IntPtr, UIntPtr, object, string
    };
    public WT GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte rawTypeKind)
    {
        var t = r.GetTypeDefinition(h);
        if (t.BaseType.Kind == HandleKind.TypeReference && r.GetString(r.GetTypeReference((TypeReferenceHandle)t.BaseType).Name) == "Enum")
        {
            // an enum: its underlying type (the instance field value__)
            foreach (var fh in t.GetFields())
            {
                var f = r.GetFieldDefinition(fh);
                if ((f.Attributes & System.Reflection.FieldAttributes.Static) == 0) return f.DecodeSignature(this, null);
            }
        }
        return rawTypeKind == (byte)SignatureTypeKind.ValueType ? new WT("i32", IsStruct: true) : I32;
    }
    public WT GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte rawTypeKind)
    {
        var t = r.GetTypeReference(h);
        var name = r.GetString(r.GetTypeReference(h).Namespace) + "." + r.GetString(t.Name);
        return name switch
        {
            "System.IntPtr" or "System.UIntPtr" => I32,
            _ => rawTypeKind == (byte)SignatureTypeKind.ValueType ? throw new Exception("a value type of another assembly: " + name) : I32,
        };
    }
    public WT GetFunctionPointerType(MethodSignature<WT> s) => new("i32", Fn: s);
    public WT GetPointerType(WT e) => I32;
    public WT GetByReferenceType(WT e) => I32;
    public WT GetSZArrayType(WT e) => I32;
    public WT GetArrayType(WT e, ArrayShape s) => I32;
    public WT GetGenericInstantiation(WT g, ImmutableArray<WT> a) => g;
    public WT GetGenericMethodParameter(object? c, int i) => throw new NotSupportedException();
    public WT GetGenericTypeParameter(object? c, int i) => throw new NotSupportedException();
    public WT GetModifiedType(WT m, WT u, bool req) => u;
    public WT GetPinnedType(WT e) => e;
    public WT GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte k) => r.GetTypeSpecification(h).DecodeSignature(this, c);
}
