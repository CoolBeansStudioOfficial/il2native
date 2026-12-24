using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Reading;

/// <summary>
/// Finds what every operation stands for, from the leaves up. Everything is one repeat, because what an operation makes can depend on the
/// type of any other: a variable of a query has the type of what it was given, whatever the C# compiler believes about null.
/// </summary>
[Stage(
    Reads = [
        typeof(Name), typeof(Typed), typeof(Field), typeof(Rules.Declared), typeof(Words), typeof(Body), typeof(Variable), typeof(Referent), typeof(RangeColumn), typeof(Slot), typeof(Operation), typeof(OptionalOf),
        typeof(SetOf), typeof(ReferenceTo), typeof(GivenAs), typeof(HasFloat), typeof(Sequences), typeof(Changed), typeof(Follower), typeof(IsCarried)],
    Rules = [typeof(Evaluating)])]
public static class Understanding;

[Repeat(BoundedBy = "how deep operations are nested and how long queries are")]
static class Evaluating
{
    // Values.

    [Rule]
    static Facts<Made> AtOnce(Table<Operation> all) =>
        from op in all.Rows
        let kind = Making.AtOnce(op)
        where kind != NodeKind.Absent
        select new Made(op, Slots.Itself, kind, Making.TypeAtOnce(op), kind == NodeKind.Parts && op.Target is { } target ? target.Table : null, Making.NameAtOnce(op), Making.NumberAtOnce(op), null);

    [Rule] static Facts<Value> Itself(Table<Made> made) => from one in made.Rows where one.Slot == Slots.Itself select new Value(one.By, one);

    [Rule] static Facts<Known> InSlot(Table<Made> made) => from one in made.Rows where one.Slot is > Slots.Itself and < Slots.Key || one.Slot == Slots.Group select new Known(one.By, one.Slot, one);

    [Rule] static Facts<Value> Same(Table<Operation> all) => from op in all.Rows from other in Making.SameAs(op) from value in other.Value select new Value(op, value);

    [Rule] static Facts<Value> Seen(Table<Raw> raw) => from one in raw where !Making.IsUnwrapped(one.Operation, one.Made) select new Value(one.Operation, one.Made);

    [Rule]
    static Facts<Made> Present(Table<Raw> raw) =>
        from one in raw where Making.IsUnwrapped(one.Operation, one.Made) select new Made(one.Operation, Slots.Itself, NodeKind.ValueOf, Making.InsideOf(one.Made.Type), null, null, 0, null);

    [Rule]
    static Facts<Holds> InPresent(Table<Raw> raw) =>
        from one in raw
        where Making.IsUnwrapped(one.Operation, one.Made)
        from value in one.Operation.Value
        where value.By == one.Operation && value.Kind == NodeKind.ValueOf && value.Slot == Slots.Itself
        select new Holds(value, 0, 0, one.Made, null, one.Operation);

    // What things are made of.

    [Rule]
    static Facts<Takes> PartsOfOperation(Table<Made> made, Table<Slot> roles) =>
        from one in made.Rows
        join role in roles on true equals role.Is
        from part in Making.PartOf(one, role.Number)
        select new Takes(one, role.Number, part);

    [Rule] static Facts<Holds> PartsTaken(Table<Takes> all) => from one in all from value in one.Part.Value select new Holds(one.Of, one.Role, 0, value, Making.WantedFor(one.Of, one.Role), one.Part);

    [Rule]
    static Facts<Holds> PartsInSlots(Table<Made> made, Table<Slot> roles, Table<Known> known) =>
        from one in made.Rows
        join role in roles on true equals role.Is
        let slot = Making.SlotOf(one, role.Number)
        where slot > 0
        join part in known on new { Operation = one.By, Slot = slot } equals new { part.Operation, part.Slot }
        select new Holds(one, role.Number, 0, part.Made, null, one.By);

    [Rule]
    static Facts<Holds> ResultOfTotal(Table<Made> made) =>
        from one in made.Rows where one.Kind == NodeKind.Total from result in one.By.Value select new Holds(one, 0, 0, result, null, one.By);

    // Lists: arguments, and the parts of new values.

    [Rule]
    static Facts<Holds> Arguments(Table<Operation> all) =>
        from item in all.Rows
        from whole in item.Parent
        where whole.Form is Form.Call or Form.Create
        from made in whole.Value
        where made.By == whole && made.Kind is NodeKind.Make or NodeKind.Call or NodeKind.CallPiece && item != whole.On
        from value in item.Value
        select new Holds(made, 0, item.Place, value, made.Kind == NodeKind.Make ? null : item.As, item);

    [Rule]
    static Facts<MemberOf> Columns(Table<Operation> all) =>
        from item in all.Rows
        from whole in item.Parent
        where whole.Form == Form.Create
        from made in whole.Value
        where made.Kind == NodeKind.Parts
        from table in made.Table from column in table.Columns.At(item.Place) from value in item.Value
        select new MemberOf(made, column.Name, item.Place, value);

    [Rule]
    static Facts<MemberOf> Named(Table<Operation> all) =>
        from item in all.Rows
        where item.Form == Form.Part
        from whole in item.Parent
        where whole.Form is Form.Anonymous or Form.Tuple
        from made in whole.Value from name in item.Text from value in item.Value
        select new MemberOf(made, name, item.Place, value);

    // Variables of C#.

    static bool Declares(Ref<Operation> op) => op.In.Kind switch
    {
        BodyKind.Function => op.Form is Form.Parameter or Form.Declare or Form.Loop,
        BodyKind.Description => op.Form == Form.Parameter,
        _ => false,
    };

    [Rule]
    static Facts<Made> Variables(Table<Operation> all) =>
        from op in all.Rows where Declares(op) from type in op.Type select new Made(op, Slots.Variable, NodeKind.Local, type, null, null, 0, null);

    [Rule]
    static Facts<Made> Tables(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Parameter && op.In.Kind == BodyKind.Rule
        from variable in op.Variable from table in variable.Table
        select new Made(op, Slots.Variable, NodeKind.Whole, null, table, null, 0, null);

    [Rule]
    static Facts<Bound> Declared(Table<Made> made) =>
        from one in made.Rows
        where one.Slot == Slots.Variable && one.By.Form is Form.Parameter or Form.Declare or Form.Loop
        from variable in one.By.Variable
        select new Bound(variable, one);

    [Rule]
    static Facts<Bound> Described(Table<Operation> all) =>
        from op in all.Rows where op.Form == Form.Declare && op.In.Kind == BodyKind.Description from variable in op.Variable from initial in op.A from value in initial.Value select new Bound(variable, value);

    [Rule] static Facts<Raw> Uses(Table<Operation> all) => from op in all.Rows where op.Form == Form.Use from variable in op.Variable from made in variable.Bound select new Raw(op, made);

    // Conversions and operators.

    [Rule]
    static Facts<Value> NotConverted(Table<Operation> all) =>
        from op in all.Rows where op.Form == Form.Convert from operand in op.A from value in operand.Value where Making.IsSameValue(op, value) select new Value(op, value);

    [Rule]
    static Facts<Made> Converted(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Convert
        from operand in op.A from value in operand.Value
        let kind = Making.Converted(op, value)
        where kind != NodeKind.Absent
        select new Made(op, Slots.Itself, kind, op.Type, null, null, 0, null);

    // What becomes optional is converted first. That to its own type is none.
    [Rule]
    static Facts<Made> ConvertedInside(Table<Made> made) =>
        from one in made.Rows where one.Kind == NodeKind.Some && one.By.Form == Form.Convert from type in one.Type from inside in type.Of select new Made(one.By, Slots.Has, NodeKind.Convert, inside, null, null, 0, null);

    [Rule]
    static Facts<Made> Unaries(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Unary
        from operand in op.A from value in operand.Value
        where Making.OfUnary(op, value) != NodeKind.Absent
        select new Made(op, Slots.Itself, NodeKind.Unary, value.Type, null, null, Making.UnaryOf(op.Number), null);

    [Rule]
    static Facts<Value> Plus(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Unary && (Microsoft.CodeAnalysis.Operations.UnaryOperatorKind)op.Number == Microsoft.CodeAnalysis.Operations.UnaryOperatorKind.Plus && !op.HasMethod && !op.IsLifted
        from operand in op.A from value in operand.Value
        where Making.IsSingle(value)
        select new Value(op, value);

    [Rule]
    static Facts<Made> Binaries(Table<Operation> all, Table<Slot> slots) =>
        from op in all.Rows
        where op.Form == Form.Binary
        from a in op.A from b in op.B from left in a.Value from right in b.Value
        join slot in slots on true equals slot.Is
        let kind = Making.OfBinary(op, left, right, slot.Number)
        where kind != NodeKind.Absent
        select new Made(op, slot.Number, kind, Making.TypeOfBinary(op, left, right, kind, slot.Number), null, null, Making.NumberOfBinary(op, left, kind, slot.Number), null);

    // Where one side of a comparison may be missing, the other is one that is present.
    static Ref<Typed>? Either(Ref<Made> left, Ref<Made> right) => Making.IsOptional(left.Type) ? left.Type : right.Type;

    [Rule]
    static Facts<Holds> SidesOfEquality(Table<Operation> all, Table<Slot> roles) =>
        from op in all.Rows
        where op.Form == Form.Binary && Making.IsEquality(op.Number)
        from made in op.Value
        where made.Kind == NodeKind.Binary
        from a in op.A from b in op.B from left in a.Value from right in b.Value
        join role in roles on true equals role.Is
        where role.Number < 2
        select new Holds(made, role.Number, 0, role.Number == 0 ? left : right, Either(left, right), op);

    // Properties, fields, and what is called on a value.

    [Rule]
    static Facts<Made> Properties(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Property
        from target in op.Target from owner in op.On from whose in owner.Value
        let kind = Making.OfProperty(target.Member, whose)
        where kind != NodeKind.Absent
        from type in Making.TypeOfProperty(op, kind, target, whose)
        select new Made(op, Slots.Has, kind, type, Making.TableOfProperty(kind, target, whose), Making.ColumnOf(target, whose) is { } column ? column.Name : null, Making.IsDirect(kind, whose), null);

    [Rule] static Facts<Raw> OfProperties(Table<Made> made) => from one in made.Rows where one.By.Form == Form.Property && one.Slot == Slots.Has select new Raw(one.By, one);

    [Rule]
    static Facts<Raw> OfParts(Table<Operation> all, Table<MemberOf> members) =>
        from op in all.Rows
        where op.Form is Form.Property or Form.Field
        from target in op.Target from owner in op.On from whose in owner.Value
        where whose.Kind == NodeKind.Parts
        join member in members on new { Parts = whose, Name = op.Form == Form.Field ? target.Shown : target.Name } equals new { member.Parts, member.Name }
        select new Raw(op, member.Made);

    [Rule]
    static Facts<Raw> OfGroups(Table<Operation> all, Table<GroupKey> keys) =>
        from op in all.Rows
        where Making.MemberOf(op) == Member.GroupingKey
        from owner in op.On from whose in owner.Value
        where whose.Kind == NodeKind.Grouped
        join key in keys on new { Step = whose.By, Path = 1L } equals new { key.Step, key.Path }
        select new Raw(op, key.Made);

    [Rule]
    static Facts<Made> CallsOn(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Call
        from owner in op.On from whose in owner.Value
        let kind = Making.OfCallOn(Making.MemberOf(op), whose)
        where kind != NodeKind.Absent
        from type in Making.TypeOfCallOn(op, kind, whose)
        select new Made(op, Slots.Itself, kind, type, null, null, 0, null);

    // Copies with changes.

    [Rule]
    static Facts<Made> Copies(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.With
        from original in op.A from value in original.Value from type in value.Type
        where Making.IsSingle(value) && type.Form == TypeForm.Named && type.Fields.Count > 0
        select new Made(op, Slots.Itself, NodeKind.Make, type, null, null, 0, null);

    [Rule]
    static Facts<Holds> ChangedFields(Table<Operation> all) =>
        from part in all.Rows
        where part.Form == Form.Part
        from copy in part.Parent
        where copy.Form == Form.With
        from made in copy.Value from type in made.Type from target in part.Target from field in target.Field from place in type.Fields.IndexOf(field) from value in part.Value
        select new Holds(made, 0, place, value, null, part);

    [Rule]
    static Facts<Made> KeptFields(Table<Made> made) =>
        from one in made.Rows
        where one.Kind == NodeKind.Make && one.By.Form == Form.With
        from type in one.Type from field in type.Fields.Rows
        where !one.By.Changed.Contains(field.Name)
        select new Made(one.By, Slots.Key, NodeKind.FieldOf, field.Type, null, field.Name, type.Fields.IndexOf(field) ?? 0, null);

    [Rule]
    static Facts<Holds> InCopies(Table<Made> made) =>
        from one in made.Rows where one.Kind == NodeKind.FieldOf && one.By.Form == Form.With from copy in one.By.Value select new Holds(copy, 0, one.Number, one, null, one.By);

    // Values that may be missing.

    [Rule]
    static Facts<Made> Asks(Table<Operation> all) =>
        from op in all.Rows
        where op.Form is Form.Coalesce or Form.Access
        from asked in op.A from value in asked.Value
        where Making.IsSingle(value) && Making.IsOptional(value.Type)
        select new Made(op, Slots.Has, NodeKind.HasValue, op.In.Bool, null, null, 0, null);

    [Rule]
    static Facts<Made> Inside(Table<Made> made) =>
        from one in made.Rows
        where one.Kind == NodeKind.HasValue && one.Slot == Slots.Has && one.By.Form is Form.Coalesce or Form.Access
        from asked in one.By.A from value in asked.Value
        select new Made(one.By, Slots.Present, NodeKind.ValueOf, Making.InsideOf(value.Type), null, null, 0, null);

    [Rule]
    static Facts<Value> Accessed(Table<Operation> all, Table<Known> known) =>
        from op in all.Rows
        where op.Form == Form.Accessed
        from access in op.On
        join inside in known on new { Operation = access, Slot = Slots.Present } equals new { inside.Operation, inside.Slot }
        select new Value(op, inside.Made);

    // What is always present is asked at once.
    static bool IsPresent(Ref<Made> value) => !Making.IsSingle(value) || !Making.IsOptional(value.Type);

    [Rule]
    static Facts<Value> AccessedPresent(Table<Operation> all) =>
        from op in all.Rows where op.Form == Form.Accessed from access in op.On from asked in access.A from value in asked.Value where IsPresent(value) select new Value(op, value);

    [Rule]
    static Facts<Value> OfPresent(Table<Operation> all) =>
        from op in all.Rows
        where op.Form is Form.Coalesce or Form.Access
        from asked in op.A from value in asked.Value
        where IsPresent(value)
        from result in op.Form == Form.Coalesce ? asked : op.B from made in result.Value
        select new Value(op, made);

    [Rule]
    static Facts<Made> Accesses(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Access
        from asked in op.A from value in asked.Value
        where !IsPresent(value)
        from member in op.B from found in member.Value from type in found.Type
        from optional in type.Form == TypeForm.Optional ? type : type.OptionalOf
        select new Made(op, Slots.Itself, NodeKind.Choose, optional, null, null, 0, null);

    [Rule]
    static Facts<Made> Nothing(Table<Made> made) =>
        from one in made.Rows where one.Kind == NodeKind.Choose && one.By.Form == Form.Access && one.Slot == Slots.Itself select new Made(one.By, 4, NodeKind.None, one.Type, null, null, 0, null);

    // Patterns.

    [Rule] static Facts<Subject> OfTests(Table<Operation> all) => from op in all.Rows where op.Form == Form.Test from asked in op.A from value in asked.Value from pattern in op.B select new Subject(pattern, value);

    [Rule] static Facts<Subject> First(Table<Subject> subjects) => from one in subjects where Making.PassesOn(one.Pattern.Form) from part in one.Pattern.A select new Subject(part, one.Made);

    [Rule] static Facts<Subject> Second(Table<Subject> subjects) => from one in subjects where one.Pattern.Form == Form.Both from part in one.Pattern.B select new Subject(part, one.Made);

    static Ref<Operation>? SwitchOf(Ref<Operation> op) => op.Form == Form.Arm ? op.Parent : op.Form == Form.Clause && op.Parent is { } section ? section.Parent : null;

    [Rule] static Facts<Subject> OfSwitches(Table<Operation> all) => from op in all.Rows from choice in SwitchOf(op) from value in choice.Kept from pattern in op.A select new Subject(pattern, value);

    [Rule]
    static Facts<Made> Patterns(Table<Subject> subjects, Table<Slot> slots) =>
        from one in subjects
        join slot in slots on true equals slot.Is
        let kind = Making.OfPattern(one.Pattern, one.Made, slot.Number)
        where kind != NodeKind.Absent
        select new Made(
            one.Pattern, slot.Number, kind, kind == NodeKind.ValueOf ? Making.InsideOf(one.Made.Type) : one.Pattern.In.Bool, null, null, Making.NumberOfPattern(one.Pattern, one.Made, kind, slot.Number), null);

    [Rule] static Facts<Holds> AskedOf(Table<Made> made) => from one in made.Rows where Making.IsOfSubject(one) from subject in one.By.Subject select new Holds(one, 0, 0, subject, null, one.By);

    [Rule]
    static Facts<Made> Nots(Table<Operation> all) =>
        from op in all.Rows where op.Form == Form.Not from inner in op.A from value in inner.Value select new Made(op, Slots.Itself, NodeKind.Unary, op.In.Bool, null, null, (long)UnaryKind.Not, null);

    static bool HasContent(Ref<Operation> pattern) => pattern.Form is Form.Declared or Form.Parts;

    [Rule]
    static Facts<LooksAt> Contents(Table<Subject> subjects) =>
        from one in subjects where HasContent(one.Pattern) && ((one.Pattern.Form == Form.Declared && one.Pattern.HasMore) || IsPresent(one.Made)) select new LooksAt(one.Pattern, one.Made);

    [Rule]
    static Facts<LooksAt> PresentContents(Table<Made> made) =>
        from one in made.Rows where one.Slot == Slots.Present && one.Kind == NodeKind.ValueOf && HasContent(one.By) select new LooksAt(one.By, one);

    [Rule]
    static Facts<LooksAt> Switched(Table<Operation> all) => from op in all.Rows where op.Form is Form.Switch or Form.Choose from asked in op.A from value in asked.Value select new LooksAt(op, value);

    static bool IsKept(Ref<Operation> op, Ref<Made> value) =>
        op.In.Kind == BodyKind.Function && Making.IsSingle(value) && value.Kind != NodeKind.Const && (op.Variable is not null || op.Form is Form.Switch or Form.Choose);

    [Rule] static Facts<Made> Variable(Table<LooksAt> all) => from one in all where IsKept(one.Operation, one.Made) select new Made(one.Operation, Slots.Variable, NodeKind.Local, one.Made.Type, null, null, 0, null);

    [Rule] static Facts<Made> Keeps(Table<LooksAt> all) => from one in all where IsKept(one.Operation, one.Made) select new Made(one.Operation, Slots.Keeps, NodeKind.Assign, null, null, null, 0, null);

    [Rule]
    static Facts<Holds> InKeeps(Table<LooksAt> all, Table<Known> known) =>
        from one in all
        where IsKept(one.Operation, one.Made)
        join statement in known on new { one.Operation, Slot = Slots.Keeps } equals new { statement.Operation, statement.Slot }
        select new Holds(statement.Made, 1, 0, one.Made, null, one.Operation);

    [Rule] static Facts<Kept> NotKept(Table<LooksAt> all) => from one in all where !IsKept(one.Operation, one.Made) select new Kept(one.Operation, one.Made);

    [Rule]
    static Facts<Kept> InVariable(Table<LooksAt> all, Table<Known> known) =>
        from one in all
        where IsKept(one.Operation, one.Made)
        join variable in known on new { one.Operation, Slot = Slots.Variable } equals new { variable.Operation, variable.Slot }
        select new Kept(one.Operation, variable.Made);

    [Rule] static Facts<Bound> ByPatterns(Table<Kept> all) => from one in all where HasContent(one.Operation) from variable in one.Operation.Variable select new Bound(variable, one.Made);

    // What a pattern asks of a part.

    [Rule]
    static Facts<Subject> OfMembers(Table<Operation> all, Table<MemberOf> members) =>
        from item in all.Rows
        where item.Form == Form.Item
        from whole in item.Parent from whose in whole.Kept
        where whose.Kind == NodeKind.Parts
        from name in item.Text
        join member in members on new { Parts = whose, Name = name } equals new { member.Parts, member.Name }
        from pattern in item.A
        select new Subject(pattern, member.Made);

    static Ref<Field>? AskedField(Ref<Operation> item, Ref<Typed> type) =>
        item.Number < 0 ? item.Target is { } target ? target.Field : null
        : type.Form == TypeForm.Named ? type.Fields.At((int)item.Number)
        : type.Form == TypeForm.Ref && type.Declared is { } table ? table.Columns.At((int)item.Number) : null;

    [Rule]
    static Facts<Made> AskedParts(Table<Operation> all) =>
        from item in all.Rows
        where item.Form == Form.Item
        from whole in item.Parent from whose in whole.Kept
        where Making.IsSingle(whose)
        from type in whose.Type
        where type.Form is TypeForm.Named or TypeForm.Ref
        from field in AskedField(item, type)
        let kind = type.Form == TypeForm.Ref ? NodeKind.ColumnOf : NodeKind.FieldOf
        select new Made(item, Slots.Has, kind, field.Type, type.Declared, field.Name, Making.IsDirect(kind, whose), null);

    [Rule]
    static Facts<Holds> InAskedParts(Table<Made> made) =>
        from one in made.Rows where one.By.Form == Form.Item && one.Slot == Slots.Has from whole in one.By.Parent from whose in whole.Kept select new Holds(one, 0, 0, whose, null, one.By);

    [Rule] static Facts<Subject> OfAskedParts(Table<Made> made) => from one in made.Rows where one.By.Form == Form.Item && one.Slot == Slots.Has from pattern in one.By.A select new Subject(pattern, one);

    // Conditions that belong together.

    [Rule]
    static Facts<Joined> OfPatterns(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Both || (op.Form == Form.Case && op.B is not null)
        from a in op.A from b in op.B from first in a.Value from second in b.Value
        select new Joined(op, op.Form == Form.Case || (Microsoft.CodeAnalysis.Operations.BinaryOperatorKind)op.Number == Microsoft.CodeAnalysis.Operations.BinaryOperatorKind.And, first, second);

    [Rule]
    static Facts<Joined> OfLists(Table<Operation> all) =>
        from op in all.Rows where op.Form is Form.Item or Form.Clause from a in op.A from before in op.Before from first in before.Value from second in a.Value select new Joined(op, op.Form == Form.Item, first, second);

    [Rule]
    static Facts<Joined> WithParts(Table<Made> made) =>
        from one in made.Rows where one.By.Form == Form.Parts && one.Slot == Slots.Has from item in one.By.First from part in item.A from asked in part.Value select new Joined(item, true, one, asked);

    [Rule] static Facts<Value> WithoutParts(Table<Made> made) => from one in made.Rows where one.By.Form == Form.Parts && one.Slot == Slots.Has && one.By.First is null select new Value(one.By, one);

    [Rule]
    static Facts<Value> Certain(Table<Joined> all) =>
        from one in all where Making.IsTrue(one.First) || Making.IsTrue(one.Second) select new Value(one.Operation, Making.IsTrue(one.First) == one.IsAnd ? one.Second : one.First);

    [Rule]
    static Facts<Made> BothOrEither(Table<Joined> all) =>
        from one in all
        where !Making.IsTrue(one.First) && !Making.IsTrue(one.Second)
        select new Made(one.Operation, Slots.Itself, NodeKind.Binary, one.Operation.In.Bool, null, null, one.IsAnd ? (long)BinaryKind.And : (long)BinaryKind.Or, null);

    [Rule]
    static Facts<Holds> InBoth(Table<Joined> all, Table<Slot> roles) =>
        from one in all
        where !Making.IsTrue(one.First) && !Making.IsTrue(one.Second)
        from made in one.Operation.Value
        join role in roles on true equals role.Is
        where role.Number < 2
        select new Holds(made, role.Number, 0, role.Number == 0 ? one.First : one.Second, null, one.Operation);

    // Choices.

    [Rule]
    static Facts<Chosen> Conditionals(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Conditional
        from a in op.A from b in op.B from c in op.C from condition in a.Value from ifTrue in b.Value from ifFalse in c.Value
        select new Chosen(op, null, null, 0, condition, ifTrue, ifFalse);

    [Rule]
    static Facts<Chosen> Descriptions(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.If && op.In.Kind == BodyKind.Description
        from a in op.A from b in op.B from c in op.C is { } otherwise ? otherwise : op.Follower from condition in a.Value from ifTrue in b.Value from ifFalse in c.Value
        select new Chosen(op, null, null, 0, condition, ifTrue, ifFalse);

    [Rule]
    static Facts<Chosen> Coalesces(Table<Operation> all, Table<Known> known, Table<Known> inside) =>
        from op in all.Rows
        where op.Form == Form.Coalesce
        from a in op.A from b in op.B from value in a.Value from otherwise in b.Value
        join has in known on new { Operation = op, Slot = Slots.Has } equals new { has.Operation, has.Slot }
        join present in inside on new { Operation = op, Slot = Slots.Present } equals new { present.Operation, present.Slot }
        select new Chosen(op, null, null, 0, has.Made, Making.IsOptional(otherwise.Type) ? value : present.Made, otherwise);

    [Rule]
    static Facts<Chosen> Arms(Table<Operation> all) =>
        from op in all.Rows where op.Form == Form.Arm from next in op.Next from a in op.A from c in op.C from condition in a.Value from value in c.Value from otherwise in next.Value select new Chosen(op, null, null, 0, condition, value, otherwise);

    [Rule]
    static Facts<Value> LastArm(Table<Operation> all) =>
        from op in all.Rows where op.Form == Form.Arm && op.Next is null from a in op.A from c in op.C from condition in a.Value where Making.IsTrue(condition) from value in c.Value select new Value(op, value);

    static NodeKind OfChoice(Ref<Made> a, Ref<Made> b) =>
        Making.IsSingle(a) && Making.IsSingle(b) ? NodeKind.Choose
        : Making.IsWritten(a.Kind) && Making.IsWritten(b.Kind) ? NodeKind.ChoosePiece
        : a.Kind == NodeKind.Parts && b.Kind == NodeKind.Parts && a.Table == b.Table ? NodeKind.Parts : NodeKind.Absent;

    [Rule]
    static Facts<Made> Choices(Table<Chosen> all) =>
        from one in all
        let kind = OfChoice(one.IfTrue, one.IfFalse)
        where kind != NodeKind.Absent
        select new Made(
            one.At, one.In is null ? Slots.Itself : Slots.Choice, kind, kind == NodeKind.Choose ? Making.IsOptional(one.IfFalse.Type) ? one.IfFalse.Type : one.IfTrue.Type : null,
            kind == NodeKind.Parts ? one.IfTrue.Table : null, one.Name, one.Place, one.In);

    [Rule]
    static Facts<Holds> InChoices(Table<Chosen> all, Table<Made> made, Table<Slot> roles) =>
        from one in all
        join choice in made.Rows on new { By = one.At, Slot = one.In is null ? Slots.Itself : Slots.Choice, one.Name, one.In } equals new { choice.By, choice.Slot, choice.Name, choice.In }
        where choice.Kind != NodeKind.Parts
        join role in roles on true equals role.Is
        where role.Number < 3
        select new Holds(choice, role.Number, 0, role.Number == 0 ? one.Condition : role.Number == 1 ? one.IfTrue : one.IfFalse, role.Number == 0 ? null : choice.Type, one.At);

    // Several values are chosen part by part.
    [Rule]
    static Facts<Chosen> InParts(Table<Chosen> all, Table<Made> made, Table<MemberOf> firsts, Table<MemberOf> seconds) =>
        from one in all
        join choice in made.Rows on new { By = one.At, Slot = one.In is null ? Slots.Itself : Slots.Choice, one.Name, one.In } equals new { choice.By, choice.Slot, choice.Name, choice.In }
        where choice.Kind == NodeKind.Parts
        join a in firsts on one.IfTrue equals a.Parts
        join b in seconds on new { Parts = one.IfFalse, a.Name } equals new { b.Parts, b.Name }
        select new Chosen(one.At, choice, a.Name, a.Place, one.Condition, a.Made, b.Made);

    [Rule]
    static Facts<MemberOf> OfChoices(Table<Made> made) =>
        from one in made.Rows where one.Slot == Slots.Choice from whole in one.In from name in one.Name select new MemberOf(whole, name, (int)one.Number, one);

    // Statements.

    [Rule]
    static Facts<Holds> InStatements(Table<Made> made) =>
        from one in made.Rows
        where Making.IsStatement(one.Kind) && one.Slot is Slots.Itself or Slots.Keeps
        from holder in Making.HolderOf(one) from whole in holder.Value
        select new Holds(whole, Making.RoleOf(one), Making.PlaceOf(one), one, null, one.By);

    [Rule]
    static Facts<Holds> Parameters(Table<Made> made) =>
        from one in made.Rows
        where one.By.Form == Form.Parameter && one.Slot == Slots.Variable && one.Kind == NodeKind.Local
        from root in one.By.Parent from whole in root.Value
        select new Holds(whole, 0, one.By.Place, one, null, one.By);

    /// <summary>The variable that a statement changes.</summary>
    static bool IsGoal(Ref<Made> made) => Knowing.IsChange(made.By.Form) && ((made.Kind == NodeKind.Assign && made.Slot == Slots.Itself) || (made.Kind == NodeKind.Convert && made.Slot == 4));

    [Rule]
    static Facts<Holds> Goals(Table<Made> made) =>
        from one in made.Rows
        where IsGoal(one)
        from goal in one.By.A from variable in goal.Variable from bound in variable.Bound
        where bound.Kind == NodeKind.Local
        select new Holds(one, 0, 0, bound, null, goal);

    [Rule]
    static Facts<Holds> Assigned(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Set
        from made in op.Value from goal in op.A from variable in goal.Variable from bound in variable.Bound from b in op.B from value in b.Value
        select new Holds(made, 1, 0, value, bound.Type, b);

    /// <summary>The type that a small integer is computed with.</summary>
    static Ref<Typed> Promoted(Ref<Typed> type, Ref<Typed> int32) => type.Form == TypeForm.Primitive && type.Primitive is Primitive.I8 or Primitive.U8 or Primitive.I16 or Primitive.U16 ? int32 : type;

    [Rule]
    static Facts<Made> ChangesWith(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.SetWith && !op.HasMethod && !op.IsLifted && !op.IsChecked
        from goal in op.A from variable in goal.Variable from bound in variable.Bound from type in bound.Type from b in op.B from value in b.Value from right in value.Type
        let kind = Making.OperatorOf(op.Number, Making.IsFloat(type))
        where kind >= 0
        select new Made(op, Slots.Present, NodeKind.Binary, Making.IsShift(op.Number) ? Promoted(type, op.In.Int32) : right, null, null, kind, null);

    [Rule]
    static Facts<Made> Counts(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Count && op.Block is not null
        from goal in op.A from variable in goal.Variable from bound in variable.Bound from type in bound.Type
        where Making.IsInteger(type)
        select new Made(op, Slots.Present, NodeKind.Binary, Promoted(type, op.In.Int32), null, null, op.Number > 0 ? (long)BinaryKind.Add : (long)BinaryKind.Subtract, null);

    // The variable is converted to what is computed with, and the result back.
    [Rule]
    static Facts<Made> Widened(Table<Made> made) => from one in made.Rows where one.Slot == Slots.Present && one.By.Form is Form.SetWith or Form.Count select new Made(one.By, 4, NodeKind.Convert, one.Type, null, null, 0, null);

    [Rule] static Facts<Made> One(Table<Made> made) => from one in made.Rows where one.Slot == Slots.Present && one.By.Form == Form.Count select new Made(one.By, 6, NodeKind.Const, one.Type, null, null, 1, null);

    [Rule]
    static Facts<Made> Narrowed(Table<Made> made) =>
        from one in made.Rows
        where one.Slot == Slots.Present && one.By.Form is Form.SetWith or Form.Count
        from goal in one.By.A from variable in goal.Variable from bound in variable.Bound
        select new Made(one.By, Slots.Has, NodeKind.Convert, bound.Type, null, null, 0, null);

    // Queries: where they begin.

    static Ref<Rules.Declared>? ScannedBy(Ref<Operation> op) =>
        !op.IsRows ? null : op.Form == Form.Use ? op.Variable is { } variable ? variable.Table : null
        : Making.MemberOf(op) == Member.TableRows && op.On is { } whose && whose.Form == Form.Use && whose.Variable is { } given ? given.Table : null;

    [Rule] static Facts<Made> Scans(Table<Operation> all) => from op in all.Rows from table in ScannedBy(op) select new Made(op, Slots.Rows, NodeKind.Scan, null, table, null, 0, null);

    [Rule] static Facts<Made> Scanned(Table<Operation> all) => from op in all.Rows from table in ScannedBy(op) from type in table.ReferenceTo select new Made(op, Slots.Variable, NodeKind.Local, type, null, null, 0, null);

    /// <summary>Whether what a query goes through are bytes and not references to them. A byte is its own value.</summary>
    static bool AreBytes(Ref<Operation> op, Ref<Typed>? row) => Making.IsBytes(row) && Making.MemberOf(op) is not (Member.TableRows or Member.RangeRows);

    [Rule]
    static Facts<Made> ScannedBytes(Table<Made> made) =>
        from one in made.Rows
        where one.Slot == Slots.Variable && one.By.IsRows && one.By.Form == Form.Use && AreBytes(one.By, one.Type)
        from type in one.Type from column in Making.FirstColumn(type)
        select new Made(one.By, Slots.Row, NodeKind.ColumnOf, column.Type, type.Declared, column.Name, 1, null);

    [Rule] static Facts<RowOf> ByReference(Table<Made> made) => from one in made.Rows from table in ScannedBy(one.By) where one.Slot == Slots.Variable && !AreBytes(one.By, one.Type) select new RowOf(one.By, one);

    [Rule] static Facts<RowOf> BySlot(Table<Made> made) => from one in made.Rows where one.Slot is Slots.Row or Slots.Group && Making.MemberOf(one.By) != Member.QuerySelectMany select new RowOf(one.By, one);

    [Rule] static Facts<RowsOf> Relations(Table<Made> made) => from one in made.Rows where one.Slot == Slots.Rows && one.By.Form != Form.Part select new RowsOf(one.By, one);

    // Their steps.

    [Rule]
    static Facts<Made> Steps(Table<Operation> all, Table<Slot> slots) =>
        from op in all.Rows
        where op.Form == Form.Call && op.IsRows
        join slot in slots on true equals slot.Is
        let kind = Making.OfStep(Making.MemberOf(op), slot.Number)
        where kind != NodeKind.Absent
        select new Made(op, slot.Number, kind, null, null, null, 0, null);

    static bool TakesRows(Ref<Made> made) => made.Kind is NodeKind.Filter or NodeKind.Group or NodeKind.Number or NodeKind.RunningTotal or NodeKind.Join or NodeKind.Expand or NodeKind.Present or NodeKind.Members;

    [Rule] static Facts<Holds> Inputs(Table<Made> made) => from one in made.Rows where TakesRows(one) from before in one.By.On from rows in before.RowsOf select new Holds(one, 0, 0, rows, null, one.By);

    [Rule] static Facts<Holds> OtherInputs(Table<Made> made) => from one in made.Rows where one.Kind == NodeKind.Join from other in one.By.A from rows in other.RowsOf select new Holds(one, 1, 0, rows, null, one.By);

    static bool KeepsRows(Member member) => member == Member.QueryWhere || Making.IsSort(member);

    [Rule] static Facts<RowOf> SameRow(Table<Operation> all) => from op in all.Rows where KeepsRows(Making.MemberOf(op)) from before in op.On from row in before.RowOf select new RowOf(op, row);

    [Rule] static Facts<RowsOf> SameRows(Table<Operation> all) => from op in all.Rows where Making.IsSort(Making.MemberOf(op)) from before in op.On from rows in before.RowsOf select new RowsOf(op, rows);

    // What a step goes on with.

    [Rule] static Facts<RowOf> Results(Table<Operation> all) => from op in all.Rows from lambda in Carrying.ResultOf(op) from result in lambda.A from row in result.Value select new RowOf(op, row);

    [Rule]
    static Facts<RowsBefore> OfSelect(Table<Operation> all) =>
        from op in all.Rows where Making.MemberOf(op) is Member.QuerySelect or Member.OrderedSelect from before in op.On from rows in before.RowsOf select new RowsBefore(op, rows);

    [Rule] static Facts<RowsBefore> OfOthers(Table<Made> made) => from one in made.Rows where one.Slot == Slots.Base && Making.TreeOf(one.By) == NodeKind.Absent select new RowsBefore(one.By, one);

    static bool HasVariables(Ref<Operation> result) => result.IsCarried && result.Last is not null;

    [Rule]
    static Facts<RowsOf> WithoutVariables(Table<Operation> all) =>
        from op in all.Rows from lambda in Carrying.ResultOf(op) from result in lambda.A where !HasVariables(result) from rows in op.RowsBefore select new RowsOf(op, rows);

    [Rule]
    static Facts<RowsOf> WithVariables(Table<Operation> all) =>
        from op in all.Rows from lambda in Carrying.ResultOf(op) from result in lambda.A where HasVariables(result) from last in result.Last from rows in last.RowsOutOf select new RowsOf(op, rows);

    [Rule]
    static Facts<RowsInto> FirstVariable(Table<Operation> all) =>
        from part in all.Rows
        where part.Form == Form.Part && part.Before is null
        from whole in part.Parent
        where whole.IsCarried
        from lambda in whole.Parent
        where lambda.Form == Form.Lambda
        from step in lambda.Parent from rows in step.RowsBefore
        select new RowsInto(part, rows);

    [Rule]
    static Facts<RowsInto> FirstInner(Table<Operation> all) =>
        from part in all.Rows
        where part.Form == Form.Part && part.Before is null
        from whole in part.Parent
        where whole.IsCarried
        from outer in whole.Parent
        where outer.Form == Form.Part
        from rows in outer.RowsInto
        select new RowsInto(part, rows);

    [Rule] static Facts<RowsInto> NextVariable(Table<Operation> all) => from part in all.Rows where part.Form == Form.Part from before in part.Before from rows in before.RowsOutOf select new RowsInto(part, rows);

    static bool IsCarriedPart(Ref<Operation> part) => part.Form == Form.Part && part.Parent is { } whole && whole.IsCarried;

    [Rule]
    static Facts<Made> Lets(Table<Operation> all) =>
        from part in all.Rows where IsCarriedPart(part) from a in part.A from value in a.Value where Making.IsComputed(value) select new Made(part, Slots.Rows, NodeKind.Let, null, null, null, 0, null);

    [Rule]
    static Facts<Made> LetVariables(Table<Operation> all) =>
        from part in all.Rows where IsCarriedPart(part) from a in part.A from value in a.Value where Making.IsComputed(value) select new Made(part, Slots.Variable, NodeKind.Local, value.Type, null, null, 0, null);

    [Rule] static Facts<Value> OfLet(Table<Made> made) => from one in made.Rows where one.By.Form == Form.Part && one.Slot == Slots.Variable select new Value(one.By, one);

    [Rule]
    static Facts<Value> OfPart(Table<Operation> all) =>
        from part in all.Rows where part.Form == Form.Part from a in part.A from value in a.Value where !IsCarriedPart(part) || !Making.IsComputed(value) select new Value(part, value);

    [Rule] static Facts<Holds> BeforeLet(Table<Made> made) => from one in made.Rows where one.Kind == NodeKind.Let from rows in one.By.RowsInto select new Holds(one, 0, 0, rows, null, one.By);

    [Rule] static Facts<Holds> InLet(Table<Made> made) => from one in made.Rows where one.Kind == NodeKind.Let from a in one.By.A from value in a.Value select new Holds(one, 2, 0, value, null, a);

    [Rule] static Facts<RowsOutOf> AfterLet(Table<Made> made) => from one in made.Rows where one.Kind == NodeKind.Let select new RowsOutOf(one.By, one);

    [Rule]
    static Facts<RowsOutOf> AfterNothing(Table<Operation> all) =>
        from part in all.Rows where IsCarriedPart(part) from a in part.A where !HasVariables(a) from value in a.Value where !Making.IsComputed(value) from rows in part.RowsInto select new RowsOutOf(part, rows);

    [Rule]
    static Facts<RowsOutOf> AfterInner(Table<Operation> all) =>
        from part in all.Rows where IsCarriedPart(part) from a in part.A where HasVariables(a) from last in a.Last from rows in last.RowsOutOf select new RowsOutOf(part, rows);

    // A second from.

    /// <summary>What it goes through, if that is not a tree.</summary>
    static Ref<Operation>? ExpandedBy(Ref<Operation> step) =>
        Making.MemberOf(step) == Member.QuerySelectMany && step.A is { } lambda && lambda.A is { } body && Making.TreeOf(body) == NodeKind.Absent ? Making.SourceOf(body) : null;

    [Rule]
    static Facts<Made> Expansions(Table<Operation> all) =>
        from step in all.Rows
        from source in ExpandedBy(step) from value in source.Value
        let kind = Making.IsSingle(value) ? Making.Expansion(value.Type) : NodeKind.Absent
        where kind != NodeKind.Absent
        select new Made(step, Slots.Base, kind, null, null, null, 0, null);

    [Rule]
    static Facts<Made> Expanded(Table<Operation> all) =>
        from step in all.Rows
        from source in ExpandedBy(step) from value in source.Value
        where Making.IsSingle(value) && Making.Expansion(value.Type) != NodeKind.Absent
        select new Made(step, Slots.Variable, NodeKind.Local, Making.MemberType(value.Type), null, null, 0, null);

    [Rule]
    static Facts<Holds> InExpansions(Table<Operation> all, Table<Known> known) =>
        from step in all.Rows
        from source in ExpandedBy(step) from value in source.Value
        join made in known on new { Operation = step, Slot = Slots.Base } equals new { made.Operation, made.Slot }
        select new Holds(made.Made, 1, 0, value, null, source);

    static bool GivesBytes(Ref<Operation> step, Ref<Made> made) =>
        made.Slot == Slots.Variable && Making.IsBytes(made.Type) && step.A is { } lambda && lambda.A is { } body && body.Type is { } type && type.Form == TypeForm.Range;

    [Rule]
    static Facts<Made> ExpandedBytes(Table<Made> made) =>
        from one in made.Rows
        where Making.MemberOf(one.By) == Member.QuerySelectMany && GivesBytes(one.By, one)
        from type in one.Type from column in Making.FirstColumn(type)
        select new Made(one.By, Slots.Row, NodeKind.ColumnOf, column.Type, type.Declared, column.Name, 1, null);

    [Rule]
    static Facts<Through> Members(Table<Made> made) =>
        from one in made.Rows
        where Making.MemberOf(one.By) == Member.QuerySelectMany && (one.Slot == Slots.Row || (one.Slot == Slots.Variable && !GivesBytes(one.By, one)))
        select new Through(one.By, one);

    // The steps along a range are a relation of their own.
    [Rule]
    static Facts<Through> Sequence(Table<Operation> all) =>
        from step in all.Rows where Making.MemberOf(step) == Member.QuerySelectMany from lambda in step.A from body in lambda.A where Making.TreeOf(body) != NodeKind.Absent from row in body.RowOf select new Through(step, row);

    [Rule]
    static Facts<RowsBefore> AlongSequence(Table<Operation> all) =>
        from step in all.Rows where Making.MemberOf(step) == Member.QuerySelectMany from lambda in step.A from body in lambda.A where Making.TreeOf(body) != NodeKind.Absent from rows in body.RowsOf select new RowsBefore(step, rows);

    // The parameters of lambdas.

    [Rule]
    static Facts<Bound> RowBefore(Table<Variable> variables) =>
        from variable in variables.Rows
        from lambda in variable.By
        where lambda.Form == Form.Lambda
        from step in lambda.Parent
        where Making.IsRowBefore(step, lambda, variable.Place)
        from before in step.On from row in before.RowOf
        select new Bound(variable, row);

    [Rule]
    static Facts<Bound> OtherRow(Table<Variable> variables) =>
        from variable in variables.Rows
        from lambda in variable.By
        where lambda.Form == Form.Lambda
        from step in lambda.Parent
        where Making.IsOtherRow(step, lambda, variable.Place)
        from other in step.A from row in other.RowOf
        select new Bound(variable, row);

    [Rule]
    static Facts<Bound> RowThrough(Table<Variable> variables) =>
        from variable in variables.Rows
        from lambda in variable.By
        where lambda.Form == Form.Lambda
        from step in lambda.Parent
        where Making.IsRowThrough(step, lambda, variable.Place)
        from row in step.Through
        select new Bound(variable, row);

    [Rule]
    static Facts<Bound> InTree(Table<Variable> variables, Table<Known> known) =>
        from variable in variables.Rows
        from lambda in variable.By
        where lambda.Form == Form.Lambda
        from step in lambda.Parent
        where Making.TreeOf(step) != NodeKind.Absent
        from table in step.TreeOver
        join made in known on new { Operation = step, Slot = Making.SlotOfParameter(step, lambda, variable, table) } equals new { made.Operation, made.Slot }
        select new Bound(variable, made.Made);

    [Rule]
    static Facts<Bound> InGroup(Table<Variable> variables) =>
        from variable in variables.Rows
        from lambda in variable.By
        where lambda.Form == Form.Lambda
        from call in lambda.Parent
        where Making.CombiningOf(Making.MemberOf(call)) >= 0
        from whose in call.On from rows in whose.Value
        where rows.Kind == NodeKind.Grouped
        from row in rows.By.Through
        select new Bound(variable, row);

    // Orders.

    [Rule]
    static Facts<Made> SortKeys(Table<Operation> all) =>
        from op in all.Rows where Making.IsSort(Making.MemberOf(op)) select new Made(op, Slots.Present, NodeKind.SortKey, null, null, null, Making.IsDescending(Making.MemberOf(op)), null);

    [Rule] static Facts<LastKey> BySort(Table<Operation> all) => from op in all.Rows where Making.IsSort(Making.MemberOf(op)) select new LastKey(op, op);

    [Rule] static Facts<LastKey> BySelect(Table<Operation> all) => from op in all.Rows where Making.MemberOf(op) == Member.OrderedSelect from before in op.On from key in before.LastKey select new LastKey(op, key);

    static bool IsOrder(Ref<Made> made) => made.Kind is NodeKind.Number or NodeKind.RunningTotal;

    [Rule] static Facts<IsOrderedBy> InSteps(Table<Made> made) => from one in made.Rows where IsOrder(one) && one.By.Form == Form.Call from before in one.By.On from key in before.LastKey select new IsOrderedBy(one, key);

    // A rule may leave its rows in an order too, which has to be complete like any other.
    [Rule]
    static Facts<Made> LastOrder(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Method && op.In.Kind == BodyKind.Rule && op.In.Returns == Shape.Facts
        from rows in op.A from key in rows.LastKey
        select new Made(op, Slots.FinalOrder, NodeKind.Number, null, null, null, 0, null);

    [Rule]
    static Facts<Holds> OrderedAtLast(Table<Made> made) =>
        from one in made.Rows where one.Slot == Slots.FinalOrder && one.By.Form == Form.Method from last in one.By.A from rows in last.RowsOf select new Holds(one, 0, 0, rows, null, one.By);

    [Rule]
    static Facts<IsOrderedBy> AtLast(Table<Made> made) =>
        from one in made.Rows where one.Slot == Slots.FinalOrder && one.By.Form == Form.Method from last in one.By.A from key in last.LastKey select new IsOrderedBy(one, key);

    [Rule]
    static Facts<IsOrderedBy> InBytes(Table<Made> made) =>
        from one in made.Rows where one.Kind == NodeKind.WriteBytes from call in one.By.A from before in call.On from key in before.LastKey select new IsOrderedBy(one, key);

    [Rule] static Facts<IsOrderedBy> Earlier(Table<IsOrderedBy> all) => from one in all where Making.IsLaterSort(Making.MemberOf(one.Key)) from before in one.Key.On select new IsOrderedBy(one.Made, before);

    [Rule]
    static Facts<Holds> InOrders(Table<IsOrderedBy> all, Table<Known> known) =>
        from one in all
        join key in known on new { Operation = one.Key, Slot = Slots.Present } equals new { key.Operation, key.Slot }
        select new Holds(one.Made, one.Made.Kind == NodeKind.WriteBytes ? 0 : 1, one.Key.Leave, key.Made, null, one.Key);

    [Rule]
    static Facts<Made> Positions(Table<Made> made) =>
        from one in made.Rows
        where IsOrder(one) && one.By.Form == Form.Call
        select new Made(one.By, Slots.Variable, NodeKind.Local, one.Kind == NodeKind.Number ? one.By.In.Int32 : one.By.In.Int64, null, null, 0, null);

    [Rule] static Facts<Made> Numbered(Table<Made> made) => from one in made.Rows where IsOrder(one) && one.By.Form == Form.Call select new Made(one.By, Slots.Row, NodeKind.Parts, null, null, null, 0, null);

    [Rule]
    static Facts<MemberOf> NumberedRow(Table<Made> made) =>
        from one in made.Rows where one.Slot == Slots.Row && Making.IsNumbering(Making.MemberOf(one.By)) from before in one.By.On from row in before.RowOf select new MemberOf(one, one.By.In.Words.Row, 0, row);

    [Rule]
    static Facts<MemberOf> NumberedPlace(Table<Made> made, Table<Known> known) =>
        from one in made.Rows
        where one.Slot == Slots.Row && Making.IsNumbering(Making.MemberOf(one.By))
        join place in known on new { Operation = one.By, Slot = Slots.Variable } equals new { place.Operation, place.Slot }
        select new MemberOf(one, Making.IsRunning(Making.MemberOf(one.By)) ? one.By.In.Words.Before : one.By.In.Words.Position, 1, place.Made);

    // Keys of joins and groups.

    /// <summary>How many parts a key can have directly.</summary>
    internal const int MostParts = 64;

    static Ref<Operation>? KeyOf(Ref<Operation> step, bool isOther) => Making.MemberOf(step) switch
    {
        Member.QueryGroupBy => isOther ? null : step.A,
        Member.QueryJoin => isOther ? step.C : step.B,
        _ => null,
    };

    [Rule]
    static Facts<KeyPart> Keys(Table<Operation> all, Table<Slot> sides) =>
        from step in all.Rows
        where Making.MemberOf(step) is Member.QueryGroupBy or Member.QueryJoin
        join side in sides on true equals side.Is
        where side.Number < 2
        from lambda in KeyOf(step, side.Number == 1) from key in lambda.A from value in key.Value
        select new KeyPart(step, side.Number == 1, 1, value);

    [Rule]
    static Facts<KeyPart> InKeys(Table<KeyPart> keys, Table<MemberOf> members) =>
        from key in keys
        where key.Made.Kind == NodeKind.Parts && key.Path > 0 && key.Path < 1L << 50
        join member in members on key.Made equals member.Parts
        where member.Place >= 0 && member.Place < MostParts
        select new KeyPart(key.Step, key.IsOther, key.Path * MostParts + member.Place, member.Made);

    [Rule]
    static Facts<Holds> KeysOfJoins(Table<KeyPart> firsts, Table<KeyPart> seconds, Table<Known> known, Table<Slot> roles) =>
        from a in firsts
        where !a.IsOther && Making.IsSingle(a.Made)
        join b in seconds on new { a.Step, IsOther = true, a.Path } equals new { b.Step, b.IsOther, b.Path }
        where Making.IsSingle(b.Made)
        join made in known on new { Operation = a.Step, Slot = Slots.Base } equals new { made.Operation, made.Slot }
        join role in roles on true equals role.Is
        where role.Number is 2 or 3
        select new Holds(made.Made, role.Number, a.Path, role.Number == 2 ? a.Made : b.Made, Either(a.Made, b.Made), a.Step);

    [Rule]
    static Facts<Made> GroupKeys(Table<KeyPart> keys) =>
        from key in keys
        where Making.MemberOf(key.Step) == Member.QueryGroupBy && (key.Made.Kind == NodeKind.Parts || Making.IsSingle(key.Made))
        let isParts = key.Made.Kind == NodeKind.Parts
        select new Made(key.Step, isParts ? Slots.KeyParts : Slots.Key, isParts ? NodeKind.Parts : NodeKind.Local, key.Made.Type, key.Made.Table, null, key.Path, null);

    [Rule]
    static Facts<GroupKey> ByPath(Table<Made> made) =>
        from one in made.Rows where one.Slot is Slots.Key or Slots.KeyParts && Making.MemberOf(one.By) == Member.QueryGroupBy select new GroupKey(one.By, one.Number, one);

    [Rule]
    static Facts<MemberOf> InGroupKeys(Table<GroupKey> keys, Table<KeyPart> given, Table<MemberOf> members, Table<GroupKey> parts) =>
        from key in keys
        where key.Made.Kind == NodeKind.Parts
        join value in given on new { key.Step, key.Path } equals new { value.Step, value.Path }
        join member in members on value.Made equals member.Parts
        join part in parts on new { key.Step, Path = key.Path * MostParts + member.Place } equals new { part.Step, part.Path }
        select new MemberOf(key.Made, member.Name, member.Place, part.Made);

    [Rule]
    static Facts<Holds> InGroups(Table<GroupKey> keys, Table<KeyPart> given, Table<Known> known, Table<Slot> roles) =>
        from key in keys
        where key.Made.Kind == NodeKind.Local
        join value in given on new { key.Step, key.Path } equals new { value.Step, value.Path }
        join rows in known on new { Operation = key.Step, Slot = Slots.Rows } equals new { rows.Operation, rows.Slot }
        join role in roles on true equals role.Is
        where role.Number is 1 or 2
        select new Holds(rows.Made, role.Number, key.Path, role.Number == 1 ? key.Made : value.Made, null, key.Step);

    [Rule]
    static Facts<Made> Groups(Table<Operation> all) =>
        from op in all.Rows where Making.MemberOf(op) == Member.QueryGroupBy select new Made(op, Slots.Group, NodeKind.Grouped, null, null, null, 0, null);

    // What a row of a group is.

    [Rule]
    static Facts<Through> Elements(Table<Operation> all) =>
        from op in all.Rows where Making.MemberOf(op) == Member.QueryGroupBy from lambda in op.B from element in lambda.A from row in element.Value select new Through(op, row);

    [Rule] static Facts<Through> OwnElements(Table<Operation> all) => from op in all.Rows where Making.MemberOf(op) == Member.QueryGroupBy && op.B is null from before in op.On from row in before.RowOf select new Through(op, row);

    // Totals.

    static bool IsInGroup(Ref<Operation> call, Ref<Made> whose) => whose.Kind == NodeKind.Grouped && Making.CombiningOf(Making.MemberOf(call)) >= 0;

    [Rule]
    static Facts<Made> Ones(Table<Operation> all) =>
        from op in all.Rows where Making.MemberOf(op) == Member.GroupingCount select new Made(op, Slots.Has, NodeKind.Const, op.In.Int32, null, null, 1, null);

    [Rule]
    static Facts<Made> TotalOfOnes(Table<Operation> all) =>
        from op in all.Rows
        where Making.MemberOf(op) == Member.GroupingCount
        from whose in op.On from rows in whose.Value
        where IsInGroup(op, rows)
        select new Made(op, Slots.Itself, NodeKind.Local, op.In.Int32, null, null, 0, null);

    [Rule]
    static Facts<Made> TotalOfValues(Table<Operation> all) =>
        from op in all.Rows
        from whose in op.On from rows in whose.Value
        where IsInGroup(op, rows)
        from lambda in op.A from body in lambda.A from value in body.Value
        where Making.CanTotal(Making.MemberOf(op), value)
        select new Made(op, Slots.Itself, NodeKind.Local, value.Type is { } type && type.Form == TypeForm.Ref ? type : op.Type, null, null, 0, null);

    static bool IsTotal(Ref<Made> made) => made.Kind == NodeKind.Local && made.Slot == Slots.Itself && Making.CombiningOf(Making.MemberOf(made.By)) >= 0;

    [Rule] static Facts<Made> Totals(Table<Made> made) => from one in made.Rows where IsTotal(one) select new Made(one.By, Slots.Present, NodeKind.Total, null, null, null, Making.CombiningOf(Making.MemberOf(one.By)), null);

    [Rule]
    static Facts<Holds> InGroupTotals(Table<Made> made, Table<Known> known) =>
        from one in made.Rows
        where one.Kind == NodeKind.Total
        from whose in one.By.On from grouped in whose.Value
        join rows in known on new { Operation = grouped.By, Slot = Slots.Rows } equals new { rows.Operation, rows.Slot }
        select new Holds(rows.Made, 3, one.By.Enter, one, null, one.By);

    // Trees.

    [Rule]
    static Facts<TreeOver> OverTables(Table<Operation> all) =>
        from op in all.Rows
        where Making.TreeOf(op) != NodeKind.Absent
        from whose in op.On
        where whose.Form == Form.Use
        from variable in whose.Variable from table in variable.Table
        select new TreeOver(op, table);

    [Rule]
    static Facts<TreeOver> OverRanges(Table<Operation> all) =>
        from op in all.Rows where Making.MemberOf(op) == Member.RangeSolveSequence from whose in op.On from range in whose.Value from type in range.Type from table in type.Declared select new TreeOver(op, table);

    [Rule]
    static Facts<StateType> States(Table<Operation> all) =>
        from op in all.Rows from start in Making.StartOf(op) from value in start.Value where Making.IsSingle(value) from type in value.Type select new StateType(op, type);

    [Rule]
    static Facts<Made> Trees(Table<TreeOver> trees) =>
        from one in trees select new Made(one.Step, Slots.Rows, Making.TreeOf(one.Step), null, one.Table, null, 0, null);

    [Rule]
    static Facts<Made> InTrees(Table<TreeOver> trees, Table<Slot> slots) =>
        from one in trees
        join slot in slots on true equals slot.Is
        from type in Making.TypeInTree(one.Step, one.Table, slot.Number)
        select new Made(one.Step, slot.Number, NodeKind.Local, type, null, null, 0, null);

    [Rule]
    static Facts<Made> StatesInTrees(Table<StateType> states, Table<Slot> slots) =>
        from one in states
        join slot in slots on true equals slot.Is
        where Making.IsStateIn(one.Step, slot.Number)
        select new Made(one.Step, slot.Number, NodeKind.Local, one.Type, null, null, 0, null);

    [Rule]
    static Facts<Made> Transitions(Table<TreeOver> trees) =>
        from one in trees where Making.HasState(Making.TreeOf(one.Step)) select new Made(one.Step, Slots.Step, NodeKind.Transition, null, null, null, 0, null);

    [Rule]
    static Facts<Made> BytesInTrees(Table<TreeOver> trees) =>
        from one in trees
        where one.Table.IsBytes && Making.HasState(Making.TreeOf(one.Step))
        from column in one.Table.Columns.At(0)
        select new Made(one.Step, Slots.Byte, NodeKind.ColumnOf, column.Type, one.Table, column.Name, 1, null);

    // The rows of a tree have names for what it gives them, or are what a chain goes through.
    [Rule]
    static Facts<Made> RowsOfTrees(Table<TreeOver> trees) => from one in trees where Making.TreeOf(one.Step) != NodeKind.Visit select new Made(one.Step, Slots.Row, NodeKind.Parts, null, null, null, 0, null);

    [Rule]
    static Facts<MemberOf> NamedInTrees(Table<Made> made, Table<Known> known) =>
        from one in made.Rows
        where one.Slot == Slots.Row && one.Kind == NodeKind.Parts && Making.TreeOf(one.By) != NodeKind.Absent
        join part in known on one.By equals part.Operation
        from name in Making.NameInTree(one.By, part.Slot)
        select new MemberOf(one, name, part.Slot, part.Made);

    [Rule]
    static Facts<RowOf> Visited(Table<Made> made) => from one in made.Rows where one.Slot == Slots.TreeRow && one.Kind == NodeKind.Local && Making.TreeOf(one.By) == NodeKind.Visit select new RowOf(one.By, one);

    // A table is one sequence, or one for each range of its rows if a single column has these.

    static bool IsAlong(Ref<Operation> op) => Making.MemberOf(op) == Member.TableSolveSequence;

    [Rule]
    static Facts<Made> OneSequence(Table<TreeOver> trees) =>
        from one in trees where IsAlong(one.Step) && one.Table.Sequences == 0 select new Made(one.Step, Slots.Base, NodeKind.Unit, null, null, null, 0, null);

    [Rule]
    static Facts<Made> Owners(Table<TreeOver> trees, Table<RangeColumn> columns) =>
        from one in trees where IsAlong(one.Step) && one.Table.Sequences == 1 join column in columns on one.Table equals column.Of select new Made(one.Step, Slots.Base, NodeKind.Scan, null, column.Owner, null, 0, null);

    [Rule]
    static Facts<Made> OwnerRows(Table<TreeOver> trees, Table<RangeColumn> columns) =>
        from one in trees
        where IsAlong(one.Step) && one.Table.Sequences == 1
        join column in columns on one.Table equals column.Of
        select new Made(one.Step, Slots.OwnerRow, NodeKind.Local, column.Owner.ReferenceTo, null, null, 0, null);

    [Rule]
    static Facts<Made> OwnerRanges(Table<TreeOver> trees, Table<RangeColumn> columns) =>
        from one in trees
        where IsAlong(one.Step) && one.Table.Sequences == 1
        join column in columns on one.Table equals column.Of
        select new Made(one.Step, Slots.Range, NodeKind.ColumnOf, column.Column.Type, column.Owner, column.Column.Name, 1, null);

    [Rule]
    static Facts<Holds> BeforeSequence(Table<Made> made) =>
        from one in made.Rows
        where one.Kind == NodeKind.SolveSequence && Making.MemberOf(one.By) == Member.RangeSolveSequence
        from lambda in one.By.Parent from step in lambda.Parent from before in step.On from rows in before.RowsOf
        select new Holds(one, 0, 0, rows, null, one.By);

    // Whole rules.

    static NodeKind OutputOf(Ref<Body> rule) => rule.Kind != BodyKind.Rule ? NodeKind.Absent : rule.Returns == Shape.Bytes ? NodeKind.WriteBytes : rule.Fact is not null ? NodeKind.Emit : NodeKind.Absent;

    [Rule]
    static Facts<Made> Outputs(Table<Body> bodies) =>
        from rule in bodies.Rows where OutputOf(rule) != NodeKind.Absent select new Made(rule.Root, Slots.Output, OutputOf(rule), null, rule.Fact, null, 0, null);

    [Rule]
    static Facts<Holds> InRules(Table<Made> made) =>
        from one in made.Rows
        where one.Kind == NodeKind.Rule
        from result in one.By.A from last in one.By.In.Returns == Shape.Bytes ? result.On : result from rows in last.RowsOf
        select new Holds(one, 0, 0, rows, null, result);

    [Rule]
    static Facts<Holds> Emitted(Table<Made> made, Table<MemberOf> members) =>
        from one in made.Rows
        where one.Kind == NodeKind.Emit
        from fact in one.Table from result in one.By.A from row in result.RowOf
        where row.Kind == NodeKind.Parts && row.Table == fact
        join member in members on row equals member.Parts
        from column in fact.Columns.At(member.Place)
        select new Holds(one, 0, member.Place, member.Made, column.Type, result);

    // Selecting a row of the fact itself gives its columns.
    [Rule]
    static Facts<Made> SameColumns(Table<Made> made) =>
        from one in made.Rows
        where one.Kind == NodeKind.Emit
        from fact in one.Table from result in one.By.A from row in result.RowOf
        where Making.IsRowOf(row)
        from column in fact.Columns.Rows
        select new Made(one.By, Slots.Column, NodeKind.ColumnOf, column.Type, fact, column.Name, fact.Columns.IndexOf(column) ?? 0, null);

    static bool IsColumnOfSame(Ref<Made> made) => made.Kind == NodeKind.ColumnOf && made.By.Form == Form.Method;

    [Rule] static Facts<Holds> InSameColumns(Table<Made> made) => from one in made.Rows where IsColumnOfSame(one) from result in one.By.A from row in result.RowOf select new Holds(one, 0, 0, row, null, result);

    [Rule]
    static Facts<Holds> EmittedSame(Table<Made> made, Table<Made> outputs) =>
        from one in made.Rows
        where IsColumnOfSame(one)
        join output in outputs.Rows on new { one.By, Slot = Slots.Output } equals new { output.By, output.Slot }
        select new Holds(output, 0, one.Number, one, null, one.By);
}
