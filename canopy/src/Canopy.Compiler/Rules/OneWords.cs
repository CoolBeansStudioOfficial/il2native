using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Whether one word orders the values of a type: it has one leaf, and that is a whole number of 32 bits or fewer.

[Repeat(BoundedBy = "how deep structs are inside each other")]
static class OneWords
{
    static bool IsSmallNumber(Ref<Typed> type) =>
        type.Form == TypeForm.Ref || ((type.Form == TypeForm.Primitive || type.Form == TypeForm.Named) && type.Fields.Count == 0 && type.Primitive != Primitive.I64 && type.Primitive != Primitive.U64 && type.Primitive != Primitive.F32 && type.Primitive != Primitive.F64);

    [Rule] static Facts<HasOneWord> Numbers(Table<Typed> types) => from type in types.Rows where IsSmallNumber(type) select new HasOneWord(type);

    // A struct of one field is as its field is.
    [Rule]
    static Facts<HasOneWord> Wrapped(Table<Typed> types) =>
        from type in types.Rows where type.Form == TypeForm.Named && type.Fields.Count == 1 from field in type.Fields.Rows where field.Type.HasOneWord select new HasOneWord(type);
}

[Stage(Reads = [typeof(Typed), typeof(Field)], Rules = [typeof(OneWords)])]
public static class FindingOneWords;
