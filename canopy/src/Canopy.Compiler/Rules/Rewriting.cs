using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The conditions of a rule that comes in the place of others: its tests in the order of what they are for, a test that is a conjunction as
// many as it has parts, and last that things are what is written for them.

/// <summary>That something is written as a part of a condition.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsWritten(Ref<Basis> By, Ref<At> Is);

/// <summary>How many conditions what is written is: one, or as many as the two that it joins together.</summary>
[Fact(Combine.Only)] public readonly partial record struct Conditions(Ref<Basis> By, Ref<At> Is, long Count);

/// <summary>A part of a test that is still to be looked at, as it is written, and how many conditions come before it.</summary>
[Fact(Combine.Any)] public readonly partial record struct PartOfTest(Ref<Basis> In, int Depth, Ref<Item> Test, long Place, Ref<At> Source, Ref<At> Is);

/// <summary>That what is written for a term is needed.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSpelt(Ref<Basis> By, Ref<At> At);

/// <summary>What is written in the place of a part.</summary>
[Fact(Combine.Only)] public readonly partial record struct WrittenAt(Ref<Basis> By, Ref<At> Part, Ref<At> Is);

/// <summary>A text, once for each different one: a term's head with the texts of its parts.</summary>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct Wording(
    NodeKind Kind, Ref<Typed>? Type, Ref<Declared>? Table, Ref<Name>? Name, int Number, Ref<Wording>? A, Ref<Wording>? B, Ref<Wording>? C);

/// <summary>The text that is written for a term.</summary>
[Fact(Combine.Any)] public readonly partial record struct SpeltAs(Ref<Basis> By, Ref<At> At, Ref<Wording> Is);

/// <summary>That what is written for a term reads as the term itself.</summary>
[Fact(Combine.Union)] public readonly partial record struct WritesAlike(Ref<Basis> By, Ref<At> At);

/// <summary>A condition of a new rule. Those that are no equalities come first.</summary>
/// <param name="Source">What the test or equality was about.</param>
/// <param name="Is">What is written.</param>
[Fact(Combine.Any)] public readonly partial record struct NewCondition(Ref<Basis> In, int Last, int Depth, Ref<Item> Test, long Place, TestKind Kind, Ref<At> Source, Ref<At> Is);

[Stage(Reads = [typeof(Term), typeof(Typed), typeof(Basis), typeof(At), typeof(AtA), typeof(AtB), typeof(AtC), typeof(IsSaidAs), typeof(NewRule), typeof(NewTest)], Rules = [typeof(Spelling1), typeof(Reaching1), typeof(Counting1), typeof(Conditioning)])]
public static class Rewriting
{
    /// <summary>More conditions than any rule has.</summary>
    internal const long Endless = 4611686018427387904L;

    internal static bool IsConjunction(Ref<Term> term) =>
        term.Kind == NodeKind.Binary && term.Number == (int)BinaryKind.And && term.Type is { } type && type.Form == TypeForm.Primitive && type.Primitive == Primitive.Bool;

    [Rule]
    static Facts<PartOfTest> Tests(Table<NewRule> rules, Table<NewTest> tests, Table<IsSaidAs> said) =>
        from rule in rules
        join test in tests on rule.By equals test.In
        where test.Kind == TestKind.Plain
        join one in said on new { By = rule.By, At = test.At } equals new { one.By, one.At }
        select new PartOfTest(rule.By, test.Depth, test.Test, 0L, test.At, one.Other);

    [Rule]
    static Facts<NewCondition> Plain(Table<PartOfTest> all) =>
        from one in all where !IsConjunction(one.Is.Term) select new NewCondition(one.In, 0, one.Depth, one.Test, one.Place, TestKind.Plain, one.Source, one.Is);

    [Rule]
    static Facts<NewCondition> OfRows(Table<NewRule> rules, Table<NewTest> tests, Table<IsSaidAs> said) =>
        from rule in rules
        join test in tests on rule.By equals test.In
        where test.Kind == TestKind.OfRow
        join one in said on new { By = rule.By, At = test.At } equals new { one.By, one.At }
        select new NewCondition(rule.By, 0, test.Depth, test.Test, 0L, TestKind.OfRow, test.At, one.Other);

    // What is written for one side of an equality may read as the other side does, and then there is nothing to ask. What is written for a term
    // is the term with what is written for what each of its parts is said as, and equal such texts are one, from the leaves up.
    [Rule]
    static Facts<WritesAlike> Alike(Table<NewRule> rules, Table<NewTest> tests, Table<IsSaidAs> said, Table<SpeltAs> spelt, Table<SpeltAs> also) =>
        from rule in rules
        join test in tests on rule.By equals test.In
        where test.Kind == TestKind.Same
        join one in said on new { By = rule.By, At = test.At } equals new { one.By, one.At }
        join a in spelt on new { By = rule.By, At = test.At } equals new { a.By, a.At }
        join b in also on new { By = rule.By, At = one.Other } equals new { b.By, b.At }
        where a.Is == b.Is
        select new WritesAlike(rule.By, test.At);

    [Rule]
    static Facts<NewCondition> Equalities(Table<NewRule> rules, Table<NewTest> tests, Table<IsSaidAs> said) =>
        from rule in rules
        join test in tests on rule.By equals test.In
        where test.Kind == TestKind.Same && test.At.Term.Kind != NodeKind.Local
        join one in said on new { By = rule.By, At = test.At } equals new { one.By, one.At }
        where one.Other != test.At && !rule.By.WritesAlike.Contains(test.At)
        select new NewCondition(rule.By, 1, test.Depth, test.Test, 0L, TestKind.Same, test.At, one.Other);
}

// What is written for the sides of equalities.

[Repeat(BoundedBy = "how deep terms are")]
static class Spelling1
{
    [Rule]
    static Facts<IsSpelt> Tested(Table<NewRule> rules, Table<NewTest> tests) =>
        from rule in rules join test in tests on rule.By equals test.In where test.Kind == TestKind.Same select new IsSpelt(rule.By, test.At);

    [Rule]
    static Facts<IsSpelt> SaidInstead(Table<NewRule> rules, Table<NewTest> tests, Table<IsSaidAs> said) =>
        from rule in rules
        join test in tests on rule.By equals test.In
        where test.Kind == TestKind.Same
        join one in said on new { By = rule.By, At = test.At } equals new { one.By, one.At }
        select new IsSpelt(rule.By, one.Other);

    // A part that is not there stands for itself, any other for what it is said as.
    [Rule]
    static Facts<WrittenAt> NoA(Table<IsSpelt> all, Table<AtA> parts) =>
        from one in all join part in parts on one.At equals part.Of where part.Part.Term.Kind == NodeKind.Absent select new WrittenAt(one.By, part.Part, part.Part);

    [Rule]
    static Facts<WrittenAt> NoB(Table<IsSpelt> all, Table<AtB> parts) =>
        from one in all join part in parts on one.At equals part.Of where part.Part.Term.Kind == NodeKind.Absent select new WrittenAt(one.By, part.Part, part.Part);

    [Rule]
    static Facts<WrittenAt> NoC(Table<IsSpelt> all, Table<AtC> parts) =>
        from one in all join part in parts on one.At equals part.Of where part.Part.Term.Kind == NodeKind.Absent select new WrittenAt(one.By, part.Part, part.Part);

    [Rule]
    static Facts<WrittenAt> SomeA(Table<IsSpelt> all, Table<AtA> parts, Table<IsSaidAs> said) =>
        from one in all
        join part in parts on one.At equals part.Of
        where part.Part.Term.Kind != NodeKind.Absent
        join other in said on new { By = one.By, At = part.Part } equals new { other.By, other.At }
        select new WrittenAt(one.By, part.Part, other.Other);

    [Rule]
    static Facts<WrittenAt> SomeB(Table<IsSpelt> all, Table<AtB> parts, Table<IsSaidAs> said) =>
        from one in all
        join part in parts on one.At equals part.Of
        where part.Part.Term.Kind != NodeKind.Absent
        join other in said on new { By = one.By, At = part.Part } equals new { other.By, other.At }
        select new WrittenAt(one.By, part.Part, other.Other);

    [Rule]
    static Facts<WrittenAt> SomeC(Table<IsSpelt> all, Table<AtC> parts, Table<IsSaidAs> said) =>
        from one in all
        join part in parts on one.At equals part.Of
        where part.Part.Term.Kind != NodeKind.Absent
        join other in said on new { By = one.By, At = part.Part } equals new { other.By, other.At }
        select new WrittenAt(one.By, part.Part, other.Other);

    [Rule]
    static Facts<IsSpelt> Deeper(Table<WrittenAt> all) => from one in all select new IsSpelt(one.By, one.Is);

    // A variable is written as the row of the new rule, whichever it is.
    [Rule]
    static Facts<Wording> Ends(Table<IsSpelt> all) =>
        from one in all
        where one.At.Term.Kind == NodeKind.Absent || one.At.Term.Kind == NodeKind.Local
        select new Wording(one.At.Term.Kind, null, null, null, 0, null, null, null);

    [Rule]
    static Facts<SpeltAs> EndsSpelt(Table<IsSpelt> all, Table<Wording> words) =>
        from one in all
        where one.At.Term.Kind == NodeKind.Absent || one.At.Term.Kind == NodeKind.Local
        join word in words.Rows on one.At.Term.Kind equals word.Kind
        where word.A == null
        select new SpeltAs(one.By, one.At, word);

    [Rule]
    static Facts<Wording> Put(Table<IsSpelt> all, Table<AtA> ones, Table<AtB> twos, Table<AtC> threes, Table<WrittenAt> x, Table<WrittenAt> y, Table<WrittenAt> z,
        Table<SpeltAs> a, Table<SpeltAs> b, Table<SpeltAs> c) =>
        from one in all
        where one.At.Term.Kind != NodeKind.Absent && one.At.Term.Kind != NodeKind.Local
        join p in ones on one.At equals p.Of
        join q in twos on one.At equals q.Of
        join r in threes on one.At equals r.Of
        join first in x on new { By = one.By, Part = p.Part } equals new { first.By, first.Part }
        join second in y on new { By = one.By, Part = q.Part } equals new { second.By, second.Part }
        join third in z on new { By = one.By, Part = r.Part } equals new { third.By, third.Part }
        join sa in a on new { By = one.By, At = first.Is } equals new { sa.By, sa.At }
        join sb in b on new { By = one.By, At = second.Is } equals new { sb.By, sb.At }
        join sc in c on new { By = one.By, At = third.Is } equals new { sc.By, sc.At }
        let term = one.At.Term
        select new Wording(term.Kind, term.Type, term.Table, term.Name, term.Number, sa.Is, sb.Is, sc.Is);

    [Rule]
    static Facts<SpeltAs> PutSpelt(Table<IsSpelt> all, Table<AtA> ones, Table<AtB> twos, Table<AtC> threes, Table<WrittenAt> x, Table<WrittenAt> y, Table<WrittenAt> z,
        Table<SpeltAs> a, Table<SpeltAs> b, Table<SpeltAs> c, Table<Wording> words) =>
        from one in all
        where one.At.Term.Kind != NodeKind.Absent && one.At.Term.Kind != NodeKind.Local
        join p in ones on one.At equals p.Of
        join q in twos on one.At equals q.Of
        join r in threes on one.At equals r.Of
        join first in x on new { By = one.By, Part = p.Part } equals new { first.By, first.Part }
        join second in y on new { By = one.By, Part = q.Part } equals new { second.By, second.Part }
        join third in z on new { By = one.By, Part = r.Part } equals new { third.By, third.Part }
        join sa in a on new { By = one.By, At = first.Is } equals new { sa.By, sa.At }
        join sb in b on new { By = one.By, At = second.Is } equals new { sb.By, sb.At }
        join sc in c on new { By = one.By, At = third.Is } equals new { sc.By, sc.At }
        join word in words.Rows on new { one.At.Term.Kind, one.At.Term.Number, A = (Ref<Wording>?)sa.Is, B = (Ref<Wording>?)sb.Is, C = (Ref<Wording>?)sc.Is }
            equals new { word.Kind, word.Number, word.A, word.B, word.C }
        where word.Type == one.At.Term.Type && word.Table == one.At.Term.Table && word.Name == one.At.Term.Name
        select new SpeltAs(one.By, one.At, word);
}

// What is written for each part of a test that is a conjunction.

[Repeat(BoundedBy = "how deep conditions are")]
static class Reaching1
{
    [Rule]
    static Facts<IsWritten> Tests(Table<NewRule> rules, Table<NewTest> tests, Table<IsSaidAs> said) =>
        from rule in rules
        join test in tests on rule.By equals test.In
        where test.Kind == TestKind.Plain
        join one in said on new { By = rule.By, At = test.At } equals new { one.By, one.At }
        select new IsWritten(rule.By, one.Other);

    [Rule]
    static Facts<IsWritten> Left(Table<IsWritten> all, Table<AtA> parts, Table<IsSaidAs> said) =>
        from one in all
        where Rewriting.IsConjunction(one.Is.Term)
        join part in parts on one.Is equals part.Of
        join other in said on new { By = one.By, At = part.Part } equals new { other.By, other.At }
        select new IsWritten(one.By, other.Other);

    [Rule]
    static Facts<IsWritten> Right(Table<IsWritten> all, Table<AtB> parts, Table<IsSaidAs> said) =>
        from one in all
        where Rewriting.IsConjunction(one.Is.Term)
        join part in parts on one.Is equals part.Of
        join other in said on new { By = one.By, At = part.Part } equals new { other.By, other.At }
        select new IsWritten(one.By, other.Other);
}

[Repeat(BoundedBy = "how deep conditions are")]
static class Counting1
{
    [Rule] static Facts<Conditions> One(Table<IsWritten> all) => from one in all where !Rewriting.IsConjunction(one.Is.Term) select new Conditions(one.By, one.Is, 1L);

    [Rule]
    static Facts<Conditions> Both(Table<IsWritten> all, Table<AtA> lefts, Table<AtB> rights, Table<IsSaidAs> said, Table<IsSaidAs> also, Table<Conditions> ones, Table<Conditions> others) =>
        from one in all
        where Rewriting.IsConjunction(one.Is.Term)
        join left in lefts on one.Is equals left.Of
        join right in rights on one.Is equals right.Of
        join a in said on new { By = one.By, At = left.Part } equals new { a.By, a.At }
        join b in also on new { By = one.By, At = right.Part } equals new { b.By, b.At }
        join x in ones on new { By = one.By, Is = a.Other } equals new { x.By, x.Is }
        join y in others on new { By = one.By, Is = b.Other } equals new { y.By, y.Is }
        where x.Count < Rewriting.Endless && y.Count < Rewriting.Endless
        select new Conditions(one.By, one.Is, x.Count + y.Count);
}

[Repeat(BoundedBy = "how deep conditions are")]
static class Conditioning
{
    [Rule]
    static Facts<PartOfTest> Left(Table<PartOfTest> all, Table<AtA> parts, Table<IsSaidAs> said) =>
        from one in all
        where Rewriting.IsConjunction(one.Is.Term)
        join part in parts on one.Is equals part.Of
        join other in said on new { By = one.In, At = part.Part } equals new { other.By, other.At }
        select new PartOfTest(one.In, one.Depth, one.Test, one.Place, one.Source, other.Other);

    [Rule]
    static Facts<PartOfTest> Right(Table<PartOfTest> all, Table<AtA> lefts, Table<AtB> parts, Table<IsSaidAs> said, Table<IsSaidAs> also, Table<Conditions> counts) =>
        from one in all
        where Rewriting.IsConjunction(one.Is.Term)
        join left in lefts on one.Is equals left.Of
        join before in also on new { By = one.In, At = left.Part } equals new { before.By, before.At }
        join count in counts on new { By = one.In, Is = before.Other } equals new { count.By, count.Is }
        join part in parts on one.Is equals part.Of
        join other in said on new { By = one.In, At = part.Part } equals new { other.By, other.At }
        where one.Place >= 0L && one.Place < 1000000000L
        select new PartOfTest(one.In, one.Depth, one.Test, one.Place + count.Count, one.Source, other.Other);
}
