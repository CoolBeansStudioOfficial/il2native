namespace Canopy.Compiler.Rules;

// Which relations are written the same but for the names of their variables, and so have the same rows in the same order. Every node gets a
// form, equal nodes the same one, from the leaves up. A variable's form is its place among the row variables of the relation.

/// <summary>What a node says, once for each different one.</summary>
/// <param name="Operator">For a variable its place.</param>
/// <param name="Parts">The forms of its parts, the last first, if it has any.</param>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct LikeForm(
    NodeKind Kind, Ref<Typed>? Type, Ref<Declared>? Table, Ref<Name>? Name, int Operator, Ref<LikeParts>? Parts);

/// <summary>One part, after those before it. Once for each different one.</summary>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct LikeParts(Ref<LikeParts>? Before, int Role, Ref<LikeForm> Part);

/// <summary>The form of a node.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasForm(Ref<Node> Node, Ref<LikeForm> Form);

/// <summary>The parts of a node up to the one with this number, as one.</summary>
[Fact(Combine.Any)] public readonly partial record struct PartsUpTo(Ref<Node> Node, int Number, Ref<LikeParts> Parts);

/// <summary>A part by its number among all, those of a node after each other in their order.</summary>
[Fact(Combine.Any)] public readonly partial record struct PartAt(Ref<Inside> Part, int Number);

[Fact(Combine.Min)] public readonly partial record struct FirstPartAt(Ref<Node> Node, int Number);

[Fact(Combine.Max)] public readonly partial record struct LastPartAt(Ref<Node> Node, int Number);

[Fact(Combine.Any)] public readonly partial record struct HasSomePart(Ref<Node> Node);

/// <summary>How many row variables the rows that a relation goes over have before its own.</summary>
[Fact(Combine.Only)] public readonly partial record struct RowDepth(Ref<Node> Relation, int Depth);

[Fact(Combine.Only)] public readonly partial record struct VariablePlace(Ref<Node> Variable, int Place);

/// <summary>The first relation that has a form.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstWithForm(Ref<LikeForm> Form, Ref<Owner> Relation);

/// <summary>The first relation that is written like this one.</summary>
[Fact(Combine.Only)] public readonly partial record struct Alike(Ref<Owner> Relation, Ref<Owner> First);

[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(byte)],
    Stages = [typeof(Likening)],
    Outputs = [typeof(Alike)])]
public static partial class Likenesses;

[Stage(Reads = [typeof(Node), typeof(Inside), typeof(Owner)], Rules = [typeof(LikeDepths), typeof(LikeForms)])]
public static class Likening
{
    [Rule]
    static Facts<PartAt> Numbered(Table<Inside> parts) =>
        from one in (from part in parts.Rows orderby part.Of, part.Role, part.Place, part select part).Number()
        select new PartAt(one.Row, one.Position);

    [Rule] static Facts<FirstPartAt> First(Table<PartAt> all) => from one in all select new FirstPartAt(one.Part.Of, one.Number);

    [Rule] static Facts<LastPartAt> Last(Table<PartAt> all) => from one in all select new LastPartAt(one.Part.Of, one.Number);

    [Rule] static Facts<HasSomePart> Some(Table<Inside> parts) => from part in parts.Rows select new HasSomePart(part.Of);

    // The variable of a scan is its first part, that of an expansion its third.
    [Rule]
    static Facts<VariablePlace> Variables(Table<RowDepth> all, Table<Inside> parts) =>
        from one in all
        join part in parts on one.Relation equals part.Of
        where part.Role == (one.Relation.Kind == NodeKind.Scan ? 0 : 2)
        select new VariablePlace(part.Part, one.Depth);

    [Rule] static Facts<FirstWithForm> Firsts(Table<Owner> owners, Table<HasForm> forms) =>
        from owner in owners.Rows join form in forms.Rows on owner.Root equals form.Node select new FirstWithForm(form.Form, owner);

    [Rule]
    static Facts<Alike> Same(Table<Owner> owners, Table<HasForm> forms, Table<FirstWithForm> firsts) =>
        from owner in owners.Rows
        join form in forms.Rows on owner.Root equals form.Node
        join first in firsts.Rows on form.Form equals first.Form
        select new Alike(owner, first.Relation);
}

[Repeat(BoundedBy = "how many variables rows have")]
static class LikeDepths
{
    [Rule] static Facts<RowDepth> Scans(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Scan select new RowDepth(node, 0);

    [Rule]
    static Facts<RowDepth> Expansions(Table<RowDepth> all, Table<Node> nodes) =>
        from one in all
        join node in nodes.Rows on new { Kind = NodeKind.Expand, First = (Ref<Node>?)one.Relation } equals new { node.Kind, node.First }
        select new RowDepth(node, one.Depth + 1);
}

[Repeat(BoundedBy = "how deep relations are")]
static class LikeForms
{
    [Rule]
    static Facts<LikeForm> Variables(Table<VariablePlace> all) =>
        from one in all select new LikeForm(NodeKind.Local, one.Variable.Type, null, null, one.Place, null);

    [Rule]
    static Facts<HasForm> VariableForms(Table<VariablePlace> all, Table<LikeForm> forms) =>
        from one in all
        join form in forms.Rows on new { Kind = NodeKind.Local, Operator = one.Place } equals new { form.Kind, form.Operator }
        where form.Type == one.Variable.Type
        select new HasForm(one.Variable, form);

    [Rule]
    static Facts<LikeForm> Leaves(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind != NodeKind.Local && !node.HasSomePart
        select new LikeForm(node.Kind, node.Type, node.Declared, node.Name, node.Operator, null);

    [Rule]
    static Facts<HasForm> LeafForms(Table<Node> nodes, Table<LikeForm> forms) =>
        from node in nodes.Rows
        where node.Kind != NodeKind.Local && !node.HasSomePart
        join form in forms.Rows on new { node.Kind, node.Operator } equals new { form.Kind, form.Operator }
        where form.Parts == null && form.Type == node.Type && form.Table == node.Declared && form.Name == node.Name
        select new HasForm(node, form);

    // The parts of a node, one after another.
    [Rule]
    static Facts<LikeParts> FirstParts(Table<PartAt> all, Table<HasForm> forms) =>
        from one in all
        where one.Part.Of.FirstPartAt == one.Number
        join form in forms.Rows on one.Part.Part equals form.Node
        select new LikeParts(null, one.Part.Role, form.Form);

    [Rule]
    static Facts<PartsUpTo> FirstSoFar(Table<PartAt> all, Table<HasForm> forms, Table<LikeParts> known) =>
        from one in all
        where one.Part.Of.FirstPartAt == one.Number
        join form in forms.Rows on one.Part.Part equals form.Node
        join parts in known.Rows on new { Role = one.Part.Role, Part = form.Form } equals new { parts.Role, parts.Part }
        where parts.Before == null
        select new PartsUpTo(one.Part.Of, one.Number, parts);

    [Rule]
    static Facts<LikeParts> NextParts(Table<PartsUpTo> all, Table<PartAt> parts, Table<HasForm> forms) =>
        from one in all
        join part in parts on one.Number + 1 equals part.Number
        where part.Part.Of == one.Node
        join form in forms.Rows on part.Part.Part equals form.Node
        select new LikeParts(one.Parts, part.Part.Role, form.Form);

    [Rule]
    static Facts<PartsUpTo> NextSoFar(Table<PartsUpTo> all, Table<PartAt> parts, Table<HasForm> forms, Table<LikeParts> known) =>
        from one in all
        join part in parts on one.Number + 1 equals part.Number
        where part.Part.Of == one.Node
        join form in forms.Rows on part.Part.Part equals form.Node
        join next in known.Rows on new { Before = (Ref<LikeParts>?)one.Parts, Role = part.Part.Role, Part = form.Form } equals new { next.Before, next.Role, next.Part }
        select new PartsUpTo(one.Node, part.Number, next);

    [Rule]
    static Facts<LikeForm> Whole(Table<PartsUpTo> all) =>
        from one in all
        where one.Node.LastPartAt == one.Number
        let node = one.Node
        select new LikeForm(node.Kind, node.Type, node.Declared, node.Name, node.Operator, one.Parts);

    [Rule]
    static Facts<HasForm> WholeForms(Table<PartsUpTo> all, Table<LikeForm> forms) =>
        from one in all
        where one.Node.LastPartAt == one.Number
        join form in forms.Rows on new { Parts = (Ref<LikeParts>?)one.Parts, one.Node.Kind, one.Node.Operator } equals new { form.Parts, form.Kind, form.Operator }
        where form.Type == one.Node.Type && form.Table == one.Node.Declared && form.Name == one.Node.Name
        select new HasForm(one.Node, form);
}
