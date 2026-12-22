#nullable enable
using Il2Native.IL.Ir;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection.Metadata;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

public sealed partial class IlCompiler
{
    enum AttributeValueKind : byte { I32, I64, F32, F64, String, Type, Box, Array }

    // Binding is independent of reachability and never creates a function, allocation witness,
    // or call edge. An unsupported named assignment or array element invalidates the entire recipe.
    sealed record AttributeValueRecipe(
        AttributeValueKind Kind, object? Value = null, TypeDesc? Type = null,
        ImmutableArray<AttributeValueRecipe> Elements = default);
    sealed record AttributeAssignmentRecipe(
        string? Name, FieldDesc? Field, MethodDesc? Setter, AttributeValueRecipe Value);
    sealed record AttributeFactoryRecipe(
        AttributeSource Source, ImmutableArray<AttributeValueRecipe> Parameters,
        ImmutableArray<AttributeAssignmentRecipe> Assignments);

    static AttributeFactoryRecipe? BindAttributeFactory(AttributeSource source)
    {
        var (_, ctor, v) = source;
        if (v.FixedArguments.Length != ctor.Signature.Length) return null;
        var args = ImmutableArray.CreateBuilder<AttributeValueRecipe>(v.FixedArguments.Length);
        for (int i = 0; i < v.FixedArguments.Length; i++)
        {
            var arg = v.FixedArguments[i];
            if (BindAttributeValue(ctor.Signature[i], arg.Value, arg.Type) is not { } value) return null;
            args.Add(value);
        }

        var assignments = ImmutableArray.CreateBuilder<AttributeAssignmentRecipe>(v.NamedArguments.Length);
        foreach (var na in v.NamedArguments)
        {
            FieldDesc? field = null;
            MethodDesc? setter = null;
            TypeDesc parameter;
            if (na.Kind == CustomAttributeNamedArgumentKind.Field)
            {
                for (TypeDesc? b = ctor.OwningType; b != null && field == null; b = b.BaseType)
                    field = b.GetFields().FirstOrDefault(x => !x.IsStatic && x.GetName() == na.Name);
                if (field == null || Kinds.Of(field.FieldType) is VK.Struct) return null;
                parameter = field.FieldType;
            }
            else
            {
                for (TypeDesc? b = ctor.OwningType; b != null && setter == null; b = b.BaseType)
                    setter = b.GetMethods().FirstOrDefault(x => !x.Signature.IsStatic && x.Signature.Length == 1 && x.GetName() == "set_" + na.Name);
                if (setter == null) return null;
                parameter = setter.Signature[0];
            }
            if (BindAttributeValue(parameter, na.Value, na.Type) is not { } value) return null;
            assignments.Add(new(na.Name, field, setter, value));
        }
        return new(source, args.MoveToImmutable(), assignments.MoveToImmutable());
    }

    static AttributeValueRecipe? BindAttributeValue(TypeDesc parameter, object? value, TypeDesc? encoded = null)
    {
        if (parameter.IsObject && value != null && encoded != null && !encoded.IsObject)
        {
            var inner = BindAttributeValue(encoded, value);
            if (inner == null) return null;
            return encoded.IsValueType && encoded.Category != TypeFlags.Nullable
                ? new(AttributeValueKind.Box, inner, encoded)
                : inner;
        }

        var t = parameter.IsEnum ? parameter.UnderlyingType : parameter;
        switch (t.Category)
        {
            case TypeFlags.Boolean: return new(AttributeValueKind.I32, value is true ? 1 : 0);
            case TypeFlags.Char: return new(AttributeValueKind.I32, value is char c ? (int)c : 0);
            case TypeFlags.SByte: case TypeFlags.Byte: case TypeFlags.Int16: case TypeFlags.UInt16: case TypeFlags.Int32: case TypeFlags.UInt32:
                return new(AttributeValueKind.I32, unchecked((int)Convert.ToInt64(value ?? 0)));
            case TypeFlags.Int64: return new(AttributeValueKind.I64, Convert.ToInt64(value ?? 0L));
            case TypeFlags.UInt64: return new(AttributeValueKind.I64, unchecked((long)Convert.ToUInt64(value ?? 0UL)));
            case TypeFlags.Single: return new(AttributeValueKind.F32, Convert.ToSingle(value ?? 0f));
            case TypeFlags.Double: return new(AttributeValueKind.F64, Convert.ToDouble(value ?? 0d));
        }
        if (t.IsString) return value is string s ? new(AttributeValueKind.String, s) : new(AttributeValueKind.I32, 0);
        if (t is MetadataType mt && mt.GetName() == "Type" && mt.GetNamespace() == "System")
            return value is TypeDesc td ? new(AttributeValueKind.Type, Type: td) : new(AttributeValueKind.I32, 0);
        if (t is ArrayType { IsSzArray: true } array && Kinds.Of(array.ElementType) is not (VK.Struct or VK.Ptr))
        {
            if (value == null) return new(AttributeValueKind.I32, 0);
            if (value is not ImmutableArray<CustomAttributeTypedArgument<TypeDesc>> items) return null;
            var elements = ImmutableArray.CreateBuilder<AttributeValueRecipe>(items.Length);
            foreach (var item in items)
            {
                if (BindAttributeValue(array.ElementType, item.Value, item.Type) is not { } child) return null;
                elements.Add(child);
            }
            return new(AttributeValueKind.Array, Type: array, Elements: elements.MoveToImmutable());
        }
        return value == null && !t.IsValueType ? new(AttributeValueKind.I32, 0) : null;
    }

    void EmitAttributeValue(LowBuilder e, AttributeValueRecipe recipe, bool intoArray = false)
    {
        switch (recipe.Kind)
        {
            case AttributeValueKind.I32: e.I32((int)recipe.Value!); break;
            case AttributeValueKind.I64: e.I64((long)recipe.Value!); break;
            case AttributeValueKind.F32: e.F32((float)recipe.Value!); break;
            case AttributeValueKind.F64: e.F64((double)recipe.Value!); break;
            case AttributeValueKind.String: e.I32Addr(StringLiteral((string)recipe.Value!)); break;
            case AttributeValueKind.Type:
                var td = recipe.Type!;
                Reflectable(td);
                e.Tid(TypeId(td)); e.Call(FunctionFor(CoreMethod("System", "Type", "FromId")));
                break;
            case AttributeValueKind.Box:
                var boxed = recipe.Type!;
                Boxed(boxed);
                int n = Kinds.SizeOf(boxed), b = e.AddLocal(VK.I32);
                e.I32(IlContext.ObjectHeader + Math.Max(4, n)); e.Tid(TypeId(boxed)); e.Call(Rt.AllocObject); e.Set(b);
                e.Get(b); EmitAttributeValue(e, (AttributeValueRecipe)recipe.Value!);
                StoreAttributeValue(e, n, Kinds.Of(boxed.IsEnum ? boxed.UnderlyingType : boxed), IlContext.ObjectHeader);
                e.Get(b);
                if (!intoArray) _attributeTemps.Add(b);
                break;
            case AttributeValueKind.Array:
                var array = (ArrayType)recipe.Type!;
                Constructed(array);
                Reflectable(array);
                var element = array.ElementType;
                int size = Kinds.SizeOf(element), data = ArrayDataOffset(array), arr = e.AddLocal(VK.I32);
                e.I32(recipe.Elements.Length); e.I32(size); e.Tid(TypeId(array)); e.Call(Rt.AllocArray); e.Set(arr);
                for (int i = 0; i < recipe.Elements.Length; i++)
                {
                    e.Get(arr); EmitAttributeValue(e, recipe.Elements[i], intoArray: true);
                    StoreAttributeValue(e, size, Kinds.Of(element), data + i * size);
                }
                e.Get(arr);
                if (!intoArray) _attributeTemps.Add(arr);
                break;
            default: throw new InvalidOperationException($"Unrecognized attribute recipe {recipe.Kind}");
        }
    }

    static void StoreAttributeValue(LowBuilder e, int size, VK kind, int offset) =>
        e.Store((size, kind) switch
        {
            (1, _) => LOp.I32Store8,
            (2, _) => LOp.I32Store16,
            (_, VK.I64) => LOp.I64Store,
            (_, VK.F32) => LOp.F32Store,
            (_, VK.F64) => LOp.F64Store,
            _ => LOp.I32Store,
        }, offset);
}

