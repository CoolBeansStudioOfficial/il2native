using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What a step of a plan means in the general form, and what clauses say of a tree or of groups, as lines. A line makes an expression of
// those before it, or puts one somewhere. Whoever reads them only does what each one says.

/// <summary>What a line does. A, B, C and D are lines before it, unless it says otherwise. -1 is the condition as it is so far.</summary>
public enum Does
{
    /// <summary>The line is a part of the plan.</summary>
    Given,

    /// <summary>A new variable of the type of a part, a new total, or a new flag.</summary>
    Fresh, FreshCount, FreshFlag,

    /// <summary>The number A, of 64 bits.</summary>
    Number,

    /// <summary>A, with the names given so far replaced by their values.</summary>
    Inline,

    /// <summary>A with C in place of the variable B.</summary>
    Swap,

    /// <summary>B if A, else C, of 64 bits.</summary>
    Choose,

    /// <summary>A in 32 bits.</summary>
    Narrowed,

    /// <summary>What is in the optional A, of the type of a part. Whether A has something.</summary>
    ValueOf, HasValue,

    And,

    /// <summary>The variable that stands for the state where a step is.</summary>
    Here,

    /// <summary>A as a row of the groups' table. The row's first of its group. What is in the optional A.</summary>
    AsRow, GroupOf, Unwrap,

    /// <summary>Whether the fact that spreads, or the rule's own fact, is so of A. Whether A and B differ.</summary>
    Spread, Own, Differ,

    /// <summary>The general form begins with the rows of a table that the variable A goes through.</summary>
    Rows,

    /// <summary>A is a variable that a tree or a graph gives each row.</summary>
    Yields,

    /// <summary>Each row goes over the rows of the range A with the variable B.</summary>
    Expand,

    /// <summary>The condition is A from here on.</summary>
    Condition,

    /// <summary>The value B is named A. The total before is A and each row adds B.</summary>
    Name, Total,

    /// <summary>A state is carried from C by D, A before and B after a row. The second kind begins anew in each range.</summary>
    State, StateAnew,

    /// <summary>What a tree or graph gives a row is found, with a flag that the walk reaches it, which is A.</summary>
    Climb, Walk,

    /// <summary>A property of the part that lines are written for, by its number.</summary>
    Property,

    /// <summary>A with the maker's names in place of the columns of the fact's rows.</summary>
    Over,

    /// <summary>The maker's name for its condition. The condition of the rule.</summary>
    Made, Test,

    /// <summary>B if A, else C, of the type of B.</summary>
    ChooseAs,

    /// <summary>The part is as it was. What the rule makes, over the maker's rows.</summary>
    Keep, Results,

    /// <summary>A clause of the kind A that makes of B, which starts with C and goes on as D.</summary>
    Clause,

    /// <summary>An item of the clause: the rows of a part's table, which are A, or what A says.</summary>
    RowItem, Item,
}

/// <summary>The lines for one kind of step, or for the clauses of one kind of rule.</summary>
public enum Passage { Rows, Over, TestTrivial, Test, TestMore, Name, Present, PresentMore, Sequence, SequenceOver, Numbered, Totaled, TotaledMore, Climbed, Visited, Tree, Groups }

/// <summary>A node that lines are written for, and which. The rule owns it.</summary>
[Fact(Combine.Any)] public readonly partial record struct Begun(Ref<Node> At, Ref<Owner> Rule, Passage Which);

/// <summary>A line of a passage: what it does, which part of the node it takes, or a part of that one, and what it uses.</summary>
public readonly record struct Sentence(Does Does, int Role, int Sub, int A, int B, int C, int D);

[Fact(Combine.Any)] public readonly partial record struct Dictating(Ref<Node> At, int Number);

/// <summary>A line written for a node.</summary>
[Fact(Combine.Any)] public readonly partial record struct Dictated(Ref<Owner> Rule, Ref<Node> At, int Number, Does Does, Ref<Node>? Node, int A, int B, int C, int D);

[Stage(Reads = [typeof(Node), typeof(Inside), typeof(Owner), typeof(Begun)], Rules = [typeof(Enumerating)])]
public static class Equating
{
    /// <summary>What a line says where it takes no part of the node, and where it takes the node itself.</summary>
    internal const int None = -2, Itself = -1;

    /// <summary>In place of a part: the variable that goes through the rows of a step, and the first and second that it gives each row.</summary>
    internal const int TheRow = -3, FirstValue = -4, SecondValue = -5;

    /// <summary>Which part of a step is the variable for its rows.</summary>
    internal static int RowOf(NodeKind kind) => kind switch
    {
        NodeKind.Scan => 0,
        NodeKind.Follow => 2,
        NodeKind.Collapse or NodeKind.Visit => 3,
        NodeKind.SolveSequence or NodeKind.SolveDown => 4,
        _ => 7,
    };

    /// <summary>Which part is the first or second variable that a step gives each row, or -1.</summary>
    internal static int ValueOfStep(NodeKind kind, bool isSecond) => kind switch
    {
        NodeKind.SolveDown => isSecond ? 6 : 5,
        NodeKind.SolveUp => isSecond ? 9 : 8,
        NodeKind.Follow => isSecond ? 4 : 3,
        NodeKind.Collapse => isSecond ? -1 : 4,
        _ => -1,
    };

    static Sentence Of(Does op, int a, int b, int c, int d) => new(op, None, -1, a, b, c, d);

    /// <summary>A line that is a part of the node, or a part of a part of it.</summary>
    static Sentence Part(int role) => new(Does.Given, role, -1, 0, 0, 0, 0);

    static Sentence Within(int role, int sub) => new(Does.Given, role, sub, 0, 0, 0, 0);

    static Sentence At(Does op, int role, int a, int b, int c, int d) => new(op, role, -1, a, b, c, d);

    static Sentence Just(Does op) => Of(op, 0, 0, 0, 0);

    static Sentence Rows() => At(Does.Rows, TheRow, 0, 0, 0, 0);

    static Sentence One(Does op, int a) => Of(op, a, 0, 0, 0);

    static Sentence Two(Does op, int a, int b) => Of(op, a, b, 0, 0);

    internal static int LengthOf(Passage passage) => passage switch
    {
        Passage.Rows => 1,
        Passage.Over => 4,
        Passage.TestTrivial => 0,
        Passage.Test => 2,
        Passage.TestMore => 3,
        Passage.Name => 3,
        Passage.Present => 8,
        Passage.PresentMore => 9,
        Passage.Sequence => 11,
        Passage.SequenceOver => 14,
        Passage.Numbered => 8,
        Passage.Totaled => 3,
        Passage.TotaledMore => 5,
        Passage.Climbed => 4,
        Passage.Visited => 4,
        Passage.Tree => 22,
        _ => 34,
    };

    internal static Sentence SentenceOf(Passage passage, int number) => passage switch
    {
        Passage.Rows => Rows(),
        Passage.Over => OfOver(number),
        Passage.Test => OfTest(number),
        Passage.TestMore => OfTestMore(number),
        Passage.Name => number switch { 0 => Part(1), 1 => Part(2), _ => Two(Does.Name, 0, 1) },
        Passage.Present => number switch { 7 => One(Does.Condition, 6), _ => OfPresent(number) },
        Passage.PresentMore => number switch { 7 => Two(Does.And, -1, 6), 8 => One(Does.Condition, 7), _ => OfPresent(number) },
        Passage.Sequence => OfSequence(number),
        Passage.SequenceOver => OfSequenceOver(number),
        Passage.Numbered => OfNumbered(number),
        Passage.Totaled => number switch { 0 => Part(3), 1 => Part(2), _ => Two(Does.Total, 0, 1) },
        Passage.TotaledMore => number switch { 0 => Part(3), 1 => Part(2), 2 => One(Does.Number, 0), 3 => Of(Does.Choose, -1, 1, 2, 0), _ => Two(Does.Total, 0, 3) },
        Passage.Climbed => number switch { 0 => Rows(), 1 => At(Does.Yields, FirstValue, 0, 0, 0, 0), 2 => At(Does.Yields, SecondValue, 0, 0, 0, 0), _ => At(Does.Climb, Itself, 0, 0, 0, 0) },
        Passage.Visited => number switch { 0 => Rows(), 1 => Just(Does.FreshFlag), 2 => At(Does.Walk, Itself, 1, 0, 0, 0), _ => One(Does.Condition, 1) },
        Passage.Tree => OfTree(number),
        _ => OfGroups(number),
    };

    // A range is written over the variables of the rows alone.
    static Sentence OfOver(int number) => number switch { 0 => Part(1), 1 => One(Does.Inline, 0), 2 => Part(2), _ => Two(Does.Expand, 1, 2) };

    static Sentence OfTest(int number) => number switch { 0 => Part(1), _ => One(Does.Condition, 0) };

    static Sentence OfTestMore(int number) => number switch { 0 => Part(1), 1 => Two(Does.And, -1, 0), _ => One(Does.Condition, 1) };

    // The optional gets a name, what is in it gets one, and there is something in it.
    static Sentence OfPresent(int number) => number switch
    {
        0 => Part(1),
        1 => At(Does.Fresh, 1, 0, 0, 0, 0),
        2 => Two(Does.Name, 1, 0),
        3 => Part(2),
        4 => At(Does.ValueOf, 2, 1, 0, 0, 0),
        5 => Two(Does.Name, 3, 4),
        _ => One(Does.HasValue, 1),
    };

    // The state that the step gives has the row's variable and the state before in place of its own.
    static Sentence OfSequence(int number) => number switch
    {
        0 => Rows(),
        1 => Part(5),
        2 => Part(6),
        3 => Part(2),
        4 => Within(3, 2),
        5 => Within(3, 0),
        6 => Part(4),
        7 => Of(Does.Swap, 4, 5, 6, 0),
        8 => Within(3, 1),
        9 => Of(Does.Swap, 7, 8, 1, 0),
        _ => At(Does.State, Itself, 1, 2, 3, 9),
    };

    static Sentence OfSequenceOver(int number) => number switch
    {
        0 => Part(1),
        1 => One(Does.Inline, 0),
        2 => Part(4),
        3 => Two(Does.Expand, 1, 2),
        4 => Part(5),
        5 => Part(6),
        6 => Part(2),
        7 => One(Does.Inline, 6),
        8 => Within(3, 2),
        9 => Within(3, 0),
        10 => Of(Does.Swap, 8, 9, 2, 0),
        11 => Within(3, 1),
        12 => Of(Does.Swap, 10, 11, 4, 0),
        _ => At(Does.StateAnew, Itself, 4, 5, 7, 12),
    };

    // A total of one for each row that meets the condition, and the row's position is that.
    static Sentence OfNumbered(int number) => number switch
    {
        0 => Just(Does.FreshCount),
        1 => One(Does.Number, 1),
        2 => One(Does.Number, 0),
        3 => Of(Does.Choose, -1, 1, 2, 0),
        4 => Two(Does.Total, 0, 3),
        5 => Part(2),
        6 => One(Does.Narrowed, 0),
        _ => Two(Does.Name, 5, 6),
    };

    // What is so of a row of a tree from the start, and because it is so of its parent.
    static Sentence OfTree(int number) => number switch
    {
        0 => At(Does.Fresh, 4, 0, 0, 0, 0),
        1 => Part(1),
        2 => Part(0),
        3 => Of(Does.Swap, 1, 2, 0, 0),
        4 => Within(3, 2),
        5 => Within(3, 0),
        6 => Of(Does.Swap, 4, 5, 0, 0),
        7 => Within(3, 1),
        8 => Just(Does.Here),
        9 => Of(Does.Swap, 6, 7, 8, 0),
        10 => Part(2),
        11 => Of(Does.Clause, (int)ClauseKind.Start, 0, 10, 9),
        12 => At(Does.RowItem, Itself, 0, 0, 0, 0),
        13 => One(Does.Item, 9),
        14 => Of(Does.Clause, (int)ClauseKind.Next, 0, 10, 9),
        15 => At(Does.RowItem, Itself, 0, 0, 0, 0),
        16 => One(Does.Item, 9),
        17 => One(Does.HasValue, 3),
        18 => One(Does.Item, 17),
        19 => One(Does.Unwrap, 3),
        20 => One(Does.Own, 19),
        _ => One(Does.Item, 20),
    };

    // What it takes for a fact of groups to reach everyone in one: that it spreads along each link, or against each.
    static Sentence OfGroups(int number) => number switch
    {
        0 => At(Does.Fresh, 0, 0, 0, 0, 0),
        1 => Part(1),
        2 => Part(0),
        3 => Of(Does.Swap, 1, 2, 0, 0),
        4 => Part(2),
        5 => Of(Does.Swap, 4, 2, 0, 0),
        6 => One(Does.HasValue, 3),
        7 => One(Does.HasValue, 5),
        8 => At(Does.AsRow, Itself, 3, 0, 0, 0),
        9 => At(Does.GroupOf, Itself, 8, 0, 0, 0),
        10 => At(Does.AsRow, Itself, 9, 0, 0, 0),
        11 => At(Does.AsRow, Itself, 5, 0, 0, 0),
        12 => At(Does.GroupOf, Itself, 11, 0, 0, 0),
        13 => At(Does.AsRow, Itself, 12, 0, 0, 0),
        14 => Of(Does.Clause, (int)ClauseKind.Along, 13, None, None),
        24 => Of(Does.Clause, (int)ClauseKind.Back, 10, None, None),
        15 or 25 => At(Does.RowItem, Itself, 0, 0, 0, 0),
        16 or 26 => One(Does.Item, 6),
        17 or 27 => One(Does.Item, 7),
        18 => One(Does.Spread, 10),
        19 => One(Does.Item, 18),
        20 => Two(Does.Differ, 10, 13),
        21 => One(Does.Item, 20),
        22 => Two(Does.Differ, 13, 10),
        23 => One(Does.Item, 22),
        28 => One(Does.Spread, 13),
        29 => One(Does.Item, 28),
        30 => Two(Does.Differ, 13, 10),
        31 => One(Does.Item, 30),
        32 => Two(Does.Differ, 10, 13),
        _ => One(Does.Item, 32),
    };

    /// <summary>More than the lines of any passage.</summary>
    internal const int Most = 40;

    // Each line takes a part from where it is.

    [Rule]
    static Facts<Dictated> Alone(Table<Dictating> all, Table<Begun> begun) =>
        from one in all
        join of in begun on one.At equals of.At
        where SentenceOf(of.Which, one.Number).Role == None
        select new Dictated(of.Rule, one.At, one.Number, SentenceOf(of.Which, one.Number).Does, null,
            SentenceOf(of.Which, one.Number).A, SentenceOf(of.Which, one.Number).B, SentenceOf(of.Which, one.Number).C, SentenceOf(of.Which, one.Number).D);

    [Rule]
    static Facts<Dictated> Whole(Table<Dictating> all, Table<Begun> begun) =>
        from one in all
        join of in begun on one.At equals of.At
        where SentenceOf(of.Which, one.Number).Role == Itself
        select new Dictated(of.Rule, one.At, one.Number, SentenceOf(of.Which, one.Number).Does, one.At,
            SentenceOf(of.Which, one.Number).A, SentenceOf(of.Which, one.Number).B, SentenceOf(of.Which, one.Number).C, SentenceOf(of.Which, one.Number).D);

    [Rule]
    static Facts<Dictated> Variables(Table<Dictating> all, Table<Begun> begun, Table<Inside> parts) =>
        from one in all
        join of in begun on one.At equals of.At
        where SentenceOf(of.Which, one.Number).Role == TheRow
        join part in parts.Rows on new { Of = one.At, Role = RowOf(one.At.Kind) } equals new { part.Of, part.Role }
        select new Dictated(of.Rule, one.At, one.Number, SentenceOf(of.Which, one.Number).Does, part.Part, 0, 0, 0, 0);

    [Rule]
    static Facts<Dictated> Values(Table<Dictating> all, Table<Begun> begun, Table<Inside> parts) =>
        from one in all
        join of in begun on one.At equals of.At
        where SentenceOf(of.Which, one.Number).Role <= FirstValue
        join part in parts.Rows on new { Of = one.At, Role = ValueOfStep(one.At.Kind, SentenceOf(of.Which, one.Number).Role == SecondValue) } equals new { part.Of, part.Role }
        select new Dictated(of.Rule, one.At, one.Number, SentenceOf(of.Which, one.Number).Does, part.Part, 0, 0, 0, 0);

    [Rule]
    static Facts<Dictated> Parts(Table<Dictating> all, Table<Begun> begun, Table<Inside> parts) =>
        from one in all
        join of in begun on one.At equals of.At
        where SentenceOf(of.Which, one.Number).Role >= 0 && SentenceOf(of.Which, one.Number).Sub < 0
        join part in parts.Rows on new { Of = one.At, Role = SentenceOf(of.Which, one.Number).Role } equals new { part.Of, part.Role }
        select new Dictated(of.Rule, one.At, one.Number, SentenceOf(of.Which, one.Number).Does, part.Part,
            SentenceOf(of.Which, one.Number).A, SentenceOf(of.Which, one.Number).B, SentenceOf(of.Which, one.Number).C, SentenceOf(of.Which, one.Number).D);

    [Rule]
    static Facts<Dictated> Deeper(Table<Dictating> all, Table<Begun> begun, Table<Inside> parts, Table<Inside> within) =>
        from one in all
        join of in begun on one.At equals of.At
        where SentenceOf(of.Which, one.Number).Sub >= 0
        join part in parts.Rows on new { Of = one.At, Role = SentenceOf(of.Which, one.Number).Role } equals new { part.Of, part.Role }
        join inner in within.Rows on new { Of = part.Part, Role = SentenceOf(of.Which, one.Number).Sub } equals new { inner.Of, inner.Role }
        select new Dictated(of.Rule, one.At, one.Number, Does.Given, inner.Part, 0, 0, 0, 0);
}

[Repeat(BoundedBy = "how many lines a passage has")]
static class Enumerating
{
    [Rule] static Facts<Dictating> First(Table<Begun> all) => from one in all where Equating.LengthOf(one.Which) > 0 select new Dictating(one.At, 0);

    [Rule]
    static Facts<Dictating> Next(Table<Dictating> all, Table<Begun> begun) =>
        from one in all
        join of in begun on one.At equals of.At
        where one.Number < Equating.Most && one.Number + 1 < Equating.LengthOf(of.Which)
        select new Dictating(one.At, one.Number + 1);
}
