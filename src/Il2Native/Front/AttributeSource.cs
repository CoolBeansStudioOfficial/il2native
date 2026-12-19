#nullable enable
using System;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Types;

/// <summary>A lexical definition with an opaque metadata identity. An inventory does not decode payloads
/// or resolve unrelated constructors: a query can first inspect identity and constructor, then read values.</summary>
internal sealed class AttributeDefinition
{
    readonly EcmaModule _module;
    readonly CustomAttributeHandle _handle;
    readonly Lazy<MethodDesc?> _constructor;
    readonly Lazy<AttributeSource> _source;

    internal AttributeDefinition(EcmaModule module, CustomAttributeHandle handle)
    {
        _module = module;
        _handle = handle;
        _constructor = new(() => _module.GetObject(Metadata.Constructor, NotFoundBehavior.ReturnNull) as MethodDesc);
        _source = new(() => AttributeSource.Read(_module, Metadata, Constructor ??
            throw new BadImageFormatException($"Attribute {_handle} has no resolved constructor.")));
    }

    CustomAttribute Metadata => _module.MetadataReader.GetCustomAttribute(_handle);
    internal EcmaModule Module => _module;
    internal MethodDesc? Constructor => _constructor.Value;
    internal AttributeSource Read() => _source.Value;
    internal int RowNumber => System.Reflection.Metadata.Ecma335.MetadataTokens.GetRowNumber(_handle);
    public override string ToString() => $"{_module.Assembly.GetName().Name} attribute {RowNumber}";
}

/// <summary>An attribute already bound to its constructor and typed values, not to metadata blob bytes.</summary>
internal readonly record struct AttributeSource(EcmaModule Module, MethodDesc Constructor, CustomAttributeValue<TypeDesc> Arguments)
{
    internal static AttributeSource Read(EcmaModule module, CustomAttribute attribute, MethodDesc constructor)
    {
        try
        {
            return new(module, constructor, attribute.DecodeValue(new CustomAttributeTypeProvider(module)));
        }
        catch (Exception ex) when (ex is BadImageFormatException or TypeSystemException)
        {
            // The standard reader can refuse enums in closed generic containers.
            // The instantiated constructor's signature still specifies their types.
            return new(module, constructor, ReadFromSignature(module, attribute, constructor));
        }
    }

    // ECMA-335 II.23.3: the serialized custom attribute.
    static CustomAttributeValue<TypeDesc> ReadFromSignature(EcmaModule m, CustomAttribute ca, MethodDesc ctor)
    {
        var r = m.MetadataReader.GetBlobReader(ca.Value);
        if (r.ReadUInt16() != 1) throw new BadImageFormatException();
        var sig = ctor.Signature;
        var fixedArgs = ImmutableArray.CreateBuilder<CustomAttributeTypedArgument<TypeDesc>>();
        for (int i = 0; i < sig.Length; i++) fixedArgs.Add(ReadTyped(m, ref r, sig[i]));
        var named = ImmutableArray.CreateBuilder<CustomAttributeNamedArgument<TypeDesc>>();
        int count = r.RemainingBytes >= 2 ? r.ReadUInt16() : 0;
        for (int i = 0; i < count; i++)
        {
            var kind = r.ReadByte() switch { 0x53 => CustomAttributeNamedArgumentKind.Field, 0x54 => CustomAttributeNamedArgumentKind.Property, _ => throw new BadImageFormatException() };
            var type = ReadTag(m, ref r);
            var name = ReadSerString(ref r) ?? throw new BadImageFormatException();
            var arg = ReadTyped(m, ref r, type);
            named.Add(new CustomAttributeNamedArgument<TypeDesc>(name, kind, arg.Type, arg.Value));
        }
        return new CustomAttributeValue<TypeDesc>(fixedArgs.ToImmutable(), named.ToImmutable());
    }

    static string? ReadSerString(ref BlobReader r)
    {
        if (r.RemainingBytes > 0 && PeekByte(ref r) == 0xFF) { r.ReadByte(); return null; }
        return r.ReadSerializedString();
    }

    static byte PeekByte(ref BlobReader r) { int o = r.Offset; byte b = r.ReadByte(); r.Offset = o; return b; }

    /// <summary>The type a FieldOrPropType tag names (II.23.3: a primitive code, string, Type, boxed, an enum with its type
    /// name, an array of one of them).</summary>
    static TypeDesc ReadTag(EcmaModule m, ref BlobReader r)
    {
        byte tag = r.ReadByte();
        var ctx = m.Context;
        switch (tag)
        {
            case 0x02: return ctx.GetWellKnownType(WellKnownType.Boolean);
            case 0x03: return ctx.GetWellKnownType(WellKnownType.Char);
            case 0x04: return ctx.GetWellKnownType(WellKnownType.SByte);
            case 0x05: return ctx.GetWellKnownType(WellKnownType.Byte);
            case 0x06: return ctx.GetWellKnownType(WellKnownType.Int16);
            case 0x07: return ctx.GetWellKnownType(WellKnownType.UInt16);
            case 0x08: return ctx.GetWellKnownType(WellKnownType.Int32);
            case 0x09: return ctx.GetWellKnownType(WellKnownType.UInt32);
            case 0x0A: return ctx.GetWellKnownType(WellKnownType.Int64);
            case 0x0B: return ctx.GetWellKnownType(WellKnownType.UInt64);
            case 0x0C: return ctx.GetWellKnownType(WellKnownType.Single);
            case 0x0D: return ctx.GetWellKnownType(WellKnownType.Double);
            case 0x0E: return ctx.GetWellKnownType(WellKnownType.String);
            case 0x50: return ctx.SystemModule.GetType("System"u8, "Type"u8);
            case 0x51: return ctx.GetWellKnownType(WellKnownType.Object);
            case 0x1D: return ReadTag(m, ref r).MakeArrayType();
            case 0x55:
            {
                var name = ReadSerString(ref r) ?? throw new BadImageFormatException();
                return m.GetTypeByCustomAttributeTypeName(name);
            }
            default: throw new BadImageFormatException();
        }
    }

    /// <summary>A value of the type: the argument's type is the type unless it is object (the value is then preceded by the tag of
    /// the type it has).</summary>
    static CustomAttributeTypedArgument<TypeDesc> ReadTyped(EcmaModule m, ref BlobReader r, TypeDesc t)
    {
        if (t.IsObject) { var actual = ReadTag(m, ref r); return ReadTyped(m, ref r, actual); }
        var ctx = m.Context;
        var u = t.IsEnum ? t.UnderlyingType : t;
        object? value;
        switch (u.Category)
        {
            case TypeFlags.Boolean: value = r.ReadByte() != 0; break;
            case TypeFlags.Char: value = (char)r.ReadUInt16(); break;
            case TypeFlags.SByte: value = r.ReadSByte(); break;
            case TypeFlags.Byte: value = r.ReadByte(); break;
            case TypeFlags.Int16: value = r.ReadInt16(); break;
            case TypeFlags.UInt16: value = r.ReadUInt16(); break;
            case TypeFlags.Int32: value = r.ReadInt32(); break;
            case TypeFlags.UInt32: value = r.ReadUInt32(); break;
            case TypeFlags.Int64: value = r.ReadInt64(); break;
            case TypeFlags.UInt64: value = r.ReadUInt64(); break;
            case TypeFlags.Single: value = r.ReadSingle(); break;
            case TypeFlags.Double: value = r.ReadDouble(); break;
            default:
                if (t.IsString) { value = ReadSerString(ref r); break; }
                if (t is MetadataType mt && mt.GetName() == "Type" && mt.GetNamespace() == "System")
                {
                    var name = ReadSerString(ref r);
                    value = name == null ? null : m.GetTypeByCustomAttributeTypeName(name);
                    break;
                }
                if (t is ArrayType { IsSzArray: true } sz)
                {
                    int n = r.ReadInt32();
                    if (n == -1) { value = null; break; }
                    var items = ImmutableArray.CreateBuilder<CustomAttributeTypedArgument<TypeDesc>>(n);
                    for (int i = 0; i < n; i++) items.Add(ReadTyped(m, ref r, sz.ElementType));
                    value = items.MoveToImmutable();
                    break;
                }
                throw new BadImageFormatException();
        }
        return new CustomAttributeTypedArgument<TypeDesc>(t, value);
    }
}
