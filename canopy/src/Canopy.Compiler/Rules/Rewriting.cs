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

/// <summary>That what is written for a term reads as the term itself.</summary>
[Fact(Combine.Union)] public readonly partial record struct WritesAlike(Ref<Basis> By, Ref<At> At);

/// <summary>A condition of a new rule. Those that are no equalities come first.</summary>
/// <param name="Source">What the test or equality was about.</param>
/// <param name="Is">What is written.</param>
[Fact(Combine.Any)] public readonly partial record struct NewCondition(Ref<Basis> In, int Last, int Depth, Ref<Item> Test, long Place, TestKind Kind, Ref<At> Source, Ref<At> Is);

[Stage(Reads = [typeof(Term), typeof(Typed), typeof(Basis), typeof(At), typeof(AtA), typeof(AtB), typeof(AtC), typeof(IsSaidAs), typeof(NewRule), typeof(NewTest)], Rules = [typeof(Reaching1), typeof(Counting1), typeof(Conditioning)])]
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

    // What is written for something reads as it itself where it does the same with the same: then there is nothing to ask.
    [Rule]
    static Facts<WritesAlike> Alike(
        Table<NewRule> rules, Table<NewTest> tests, Table<IsSaidAs> said, Table<AtA> ones, Table<AtA> others, Table<AtB> ones2, Table<AtB> others2, Table<AtC> ones3, Table<AtC> others3,
        Table<IsSaidAs> a, Table<IsSaidAs> b, Table<IsSaidAs> c, Table<IsSaidAs> d, Table<IsSaidAs> e, Table<IsSaidAs> f) =>
        from rule in rules
        join test in tests on rule.By equals test.In
        where test.Kind == TestKind.Same
        join one in said on new { By = rule.By, At = test.At } equals new { one.By, one.At }
        where test.At.Term.Kind == one.Other.Term.Kind && test.At.Term.Type == one.Other.Term.Type && test.At.Term.Table == one.Other.Term.Table
            && test.At.Term.Name == one.Other.Term.Name && test.At.Term.Number == one.Other.Term.Number
        join p in ones on test.At equals p.Of
        join q in others on one.Other equals q.Of
        join r in ones2 on test.At equals r.Of
        join s in others2 on one.Other equals s.Of
        join t in ones3 on test.At equals t.Of
        join u in others3 on one.Other equals u.Of
        join pa in a on new { By = rule.By, At = p.Part } equals new { pa.By, pa.At }
        join qa in b on new { By = rule.By, At = q.Part } equals new { qa.By, qa.At }
        join ra in c on new { By = rule.By, At = r.Part } equals new { ra.By, ra.At }
        join sa in d on new { By = rule.By, At = s.Part } equals new { sa.By, sa.At }
        join ta in e on new { By = rule.By, At = t.Part } equals new { ta.By, ta.At }
        join ua in f on new { By = rule.By, At = u.Part } equals new { ua.By, ua.At }
        where pa.Other == qa.Other && ra.Other == sa.Other && ta.Other == ua.Other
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
