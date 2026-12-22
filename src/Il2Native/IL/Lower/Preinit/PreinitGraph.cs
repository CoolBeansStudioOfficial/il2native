#nullable enable
using System;
using System.Collections.Generic;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower.Preinit;

/// <summary>The statics' interpreted objects in first-encounter order. Scan and
/// materialization use one admissibility rule; ownership and layout choices
/// cannot change what values the completed interpreter produced.</summary>
internal static class PreinitGraph
{
    internal static (List<PObj> Objects, string? Refusal) Collect(
        IReadOnlyDictionary<FieldDesc, object?> statics, Func<TypeDesc, bool> supportsTypeObject,
        IReadOnlySet<PObj>? alreadyRegistered = null)
    {
        var objects = new List<PObj>();
        var seen = new HashSet<PObj>(ReferenceEqualityComparer.Instance);
        string? refusal = null;
        foreach (var value in statics.Values) Walk(value);
        return (objects, refusal);

        void Walk(object? value)
        {
            if (refusal != null) return;
            switch (value)
            {
                case float f when float.IsNaN(f):
                case double d when double.IsNaN(d):
                    refusal = "a NaN in the data";
                    break;
                case PStruct item:
                    foreach (var field in item.F.Values) Walk(field);
                    break;
                case PObj obj when alreadyRegistered?.Contains(obj) != true && seen.Add(obj):
                    objects.Add(obj);
                    switch (obj)
                    {
                        case PTypeObj type when !supportsTypeObject(type.T):
                            refusal = "a Type object in the data";
                            break;
                        case PCls instance:
                            foreach (var field in instance.F.Values) Walk(field);
                            break;
                        case PArr array:
                            foreach (var element in array.E) Walk(element);
                            break;
                        case PBox box:
                            Walk(box.V);
                            break;
                    }
                    break;
            }
        }
    }
}
