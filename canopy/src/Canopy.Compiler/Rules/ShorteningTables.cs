using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Rules as what they ask of rows and what they make of them, for finding out what can be left out.

/// <summary>A step of a pipeline: a rule or a repeat. They are in the order in which they run.</summary>
/// <param name="Rules">How many rules it has.</param>
[Table] public readonly partial record struct Turn(bool IsRepeat, int Rules);

/// <summary>How much of a rule clauses say.</summary>
public enum SayingKind
{
    /// <summary>One clause says all of it.</summary>
    Whole,

    /// <summary>
    /// It says something of the rows of a tree that is so from the start, or because it is so of a parent. There is a clause for each of the two.
    /// </summary>
    Tree,

    /// <summary>It gives each row its group.</summary>
    Groups,

    /// <summary>It does more than clauses can say.</summary>
    More,
}

/// <summary>A rule, or null as the fact it makes if it writes bytes.</summary>
[Table] public readonly partial record struct Saying(Ref<Turn> In, Ref<Declared>? Makes, SayingKind Kind);

public enum ClauseKind
{
    Rule,

    /// <summary>What a tree says of a row from the start, and what it says because of the parent.</summary>
    Start, Next,

    /// <summary>
    /// No rule, but what groups would need: that a fact spreads along a link from one end to the other, or back. Its rows, tests and facts are
    /// those of groups that are not the same.
    /// </summary>
    Along, Back,
}

/// <summary>For all rows for which some tests hold, there is a fact.</summary>
/// <param name="Place">Its place among those that make the same fact.</param>
/// <param name="Made">The fact, as an <see cref="NodeKind.Emit"/>.</param>
/// <param name="Rows">How many of its items are rows. They come first.</param>
/// <param name="Items">How many items it has.</param>
/// <param name="Begins">For a tree: the state from the start.</param>
/// <param name="Becomes">For a tree: the state after a row, where the one before it is the variable <see cref="Weighing.Here"/>.</param>
[Table] public readonly partial record struct Clause(
    Ref<Saying> Of, ClauseKind Kind, Ref<Declared> Makes, int Place, Ref<Formula> Made, int Rows, int Items, Ref<Formula>? Begins, Ref<Formula>? Becomes);

/// <summary>The variable that goes over the rows of a table, or a test.</summary>
/// <param name="Table">The table, if it is a variable. Rows of a fact that only says that something is so of rows are those with a test.</param>
[Table] public readonly partial record struct Item(Ref<Clause> Of, int Place, Ref<Formula> Formula, Ref<Declared>? Table);

/// <summary>A rule that gives each row its group, and a repeat whose fact may be one of groups.</summary>
/// <param name="Table">The table whose rows are in groups.</param>
[Table] public readonly partial record struct Grouping(Ref<Saying> Of, Ref<Turn> Repeat, Ref<Declared> Table, Ref<Clause> Along, Ref<Clause> Back);

/// <summary>That a step has to do with a table in any way but making it.</summary>
[Table] public readonly partial record struct Mention(Ref<Turn> In, Ref<Declared> Table);

/// <summary>A fact that is an output.</summary>
[Table] public readonly partial record struct IsOutput(Ref<Declared> Fact);

// What clauses are about.

[Fact(Combine.Any)] public readonly partial record struct HasMaker(Ref<Declared> Fact);

/// <summary>That a repeat makes a fact, or a rule that no single clause says. Then nothing can be put in the place of the fact.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSealed(Ref<Declared> Fact);

/// <summary>The fact that an item asks for, if one can look at what that is made from instead.</summary>
[Fact(Combine.Only)] public readonly partial record struct OpensTo(Ref<Item> Item, Ref<Declared> Fact);

[Fact(Combine.Any)] public readonly partial record struct IsSaidIn(Ref<Clause> Clause, Ref<Formula> Formula);

/// <summary>That a clause asks for the fact that it makes.</summary>
[Fact(Combine.Any)] public readonly partial record struct GoesOn(Ref<Clause> Clause);

/// <summary>That something depends on the state that a tree has before a row.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasState(Ref<Formula> Formula);

/// <summary>That something may stop being so when that state becomes true.</summary>
[Fact(Combine.Any)] public readonly partial record struct MayStop(Ref<Formula> Formula);

/// <summary>That a tree does not only pass on that something is so.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUnfit(Ref<Saying> Saying);

// How much there is to look at.

/// <summary>How many cases there are, and how many rows the largest has.</summary>
public readonly record struct Extent(int Cases, int Rows);

[Fact(Combine.Only)] public readonly partial record struct ExtentOf(Ref<Item> Item, Extent Extent);

[Fact(Combine.Only)] public readonly partial record struct ExtentUpTo(Ref<Item> Item, Extent Extent);

[Fact(Combine.Only)] public readonly partial record struct SizeOf(Ref<Clause> Clause, Extent Extent);

/// <summary>The same for all clauses that make a fact, up to one of them and for all.</summary>
[Fact(Combine.Only)] public readonly partial record struct MakersUpTo(Ref<Clause> Last, Extent Extent);

[Fact(Combine.Only)] public readonly partial record struct MakersOf(Ref<Declared> Fact, Extent Extent);

[Fact(Combine.Max)] public readonly partial record struct LastPlace(Ref<Declared> Fact, int Place);

// What is to be shown.

/// <summary>That what is so of the rows that a fact says to be so is not known to clauses.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsHidden(Ref<Declared> Fact);

/// <summary>The fact that a rule of a repeat takes over as it is.</summary>
[Fact(Combine.Only)] public readonly partial record struct TakesOver(Ref<Clause> Clause, Ref<Declared> From);

/// <summary>
/// That everything that a clause finds is to be found by a repeat without another clause, or without itself. If that one makes another fact,
/// all that the clause makes and asks for of its own fact is taken for that one.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct Goal(Ref<Clause> Of, Ref<Clause> Without, Ref<Turn> In);

/// <summary>A clause that may be used for that.</summary>
[Fact(Combine.Any)] public readonly partial record struct Proves(Ref<Goal> Goal, Ref<Clause> By);

[Fact(Combine.Min)] public readonly partial record struct FirstSaying(Ref<Declared> Fact, Ref<Saying> Saying);

[Fact(Combine.Max)] public readonly partial record struct LastSaying(Ref<Declared> Fact, Ref<Saying> Saying);

[Fact(Combine.Min)] public readonly partial record struct FirstUser(Ref<Grouping> Of, Ref<Turn> Step);

[Fact(Combine.Max)] public readonly partial record struct LastUser(Ref<Grouping> Of, Ref<Turn> Step);

/// <summary>The clause that gives rows what their groups have, if nothing else uses the fact of the groups.</summary>
[Fact(Combine.Only)] public readonly partial record struct ReaderOf(Ref<Grouping> Of, Ref<Clause> Clause);

/// <summary>That all cases of a clause are looked at.</summary>
/// <param name="As">The fact that its own is taken for.</param>
[Fact(Combine.Any)] public readonly partial record struct IsCased(Ref<Clause> Of, Ref<Declared>? As);

/// <summary>That a clause may be used in the cases of another one, itself or for what it needs.</summary>
[Fact(Combine.Any)] public readonly partial record struct MayUse(Ref<Clause> Of, Ref<Declared>? As, Ref<Clause> By);

/// <summary>That a clause is used where there are so many rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct UsedAmong(int Rows, Ref<Clause> Clause);

/// <summary>In how many ways the rows of a clause can be chosen there, up to one of them and for all.</summary>
[Fact(Combine.Only)] public readonly partial record struct WaysUpTo(int Rows, Ref<Item> Item, int Ways);

[Fact(Combine.Only)] public readonly partial record struct WaysOf(int Rows, Ref<Clause> Clause, int Ways);

/// <summary>How many rows of a fact can be found there, by the clauses up to one.</summary>
[Fact(Combine.Only)] public readonly partial record struct FoundUpTo(int Rows, Ref<Clause> Last, int Found);

/// <summary>That a clause is tried in the cases of another one.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsTried(Ref<Clause> Of, Ref<Declared>? As, Ref<Clause> By);

// Cases.

/// <summary>A clause with rows for its items up to some place.</summary>
/// <param name="Item">The last one. If it is missing, there are none yet.</param>
/// <param name="By">What makes the fact that the item asks for, if that is looked at instead.</param>
[Fact(Combine.Any, Nesting = 6000)] public readonly partial record struct Placed(Ref<Clause> Of, Ref<Placed>? Before, Ref<Item>? Item, Ref<Term>? Row, Ref<Placed>? By);

/// <summary>That rows are any rows. They are numbered from one number on, and the next is free.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAny(Ref<Placed> Placed, int From, int Next);

/// <summary>That any rows are wanted for a clause, numbered from a number on.</summary>
[Fact(Combine.Any)] public readonly partial record struct AsksAny(Ref<Clause> Clause, int From);

/// <summary>How any rows go on.</summary>
[Fact(Combine.Any)] public readonly partial record struct GoesOnWith(Ref<Placed> Before, int From, int Next, Ref<Term>? Row, Ref<Placed>? By);

/// <summary>The same without what comes after the rows.</summary>
[Fact(Combine.Only)] public readonly partial record struct RowsOf(Ref<Placed> Placed, Ref<Placed> Rows);

/// <summary>What a formula says of some rows.</summary>
[Fact(Combine.Only)] public readonly partial record struct SaysOf(Ref<Placed> Rows, Ref<Formula> Formula, Ref<Term> Term);

[Fact(Combine.Any)] public readonly partial record struct PartsOf(Ref<Placed> Rows, Ref<Formula> Formula, Ref<Term> A, Ref<Term> B, Ref<Term> C);

/// <summary>One of the ways in which a clause can make its fact, by what the facts that it asks for are made from.</summary>
[Fact(Combine.Any, Nesting = 6001)] public readonly partial record struct Case(Ref<Placed> Root, Ref<Declared>? As);

/// <summary>What there is in a case.</summary>
/// <param name="Depth">How many clauses it is behind the first.</param>
[Fact(Combine.Any)] public readonly partial record struct IsInCase(Ref<Case> In, Ref<Placed> Placed, int Depth);

/// <summary>A term in a case.</summary>
[Fact(Combine.Any, Nesting = 6002)] public readonly partial record struct At(Ref<Case> In, Ref<Term> Term);

[Fact(Combine.Only)] public readonly partial record struct AtA(Ref<At> Of, Ref<At> Part);

[Fact(Combine.Only)] public readonly partial record struct AtB(Ref<At> Of, Ref<At> Part);

[Fact(Combine.Only)] public readonly partial record struct AtC(Ref<At> Of, Ref<At> Part);

/// <summary>That a term is so in a case from the start.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsGiven(Ref<Case> In, Ref<Term> Term);

[Fact(Combine.Any)] public readonly partial record struct IsAlike(Ref<Case> In, Ref<Term> One, Ref<Term> Other);

/// <summary>All that is the same as a term in a case, itself too.</summary>
[Fact(Combine.Union)] public readonly partial record struct SameAs(Ref<At> One, Ref<At> Other);

/// <summary>That something is so because the rows of the case are there.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsKnown(Ref<At> At);

/// <summary>That it is so, by what follows from that.</summary>
[Fact(Combine.Any)] public readonly partial record struct Holds(Ref<At> At);

/// <summary>That an optional has a value.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsThere(Ref<At> At);

/// <summary>A row of a table that is there in a case.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsRow(Ref<Case> In, Ref<Declared> Table, Ref<Term> Row);

/// <summary>A row that is tried for the next item of a clause.</summary>
[Fact(Combine.Any)] public readonly partial record struct TriesRow(Ref<Case> In, Ref<Placed> Before, Ref<Item> Item, Ref<Term> Row);

/// <summary>That the items of a clause up to some place are met by rows of a case.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsMet(Ref<Case> In, Ref<Placed> Placed, int Items);

/// <summary>What a clause finds in a case.</summary>
[Fact(Combine.Any)] public readonly partial record struct Finds(Ref<Case> In, Ref<Clause> By, Ref<At> Made);

// What was shown.

/// <summary>What a case is about.</summary>
[Fact(Combine.Only)] public readonly partial record struct HeadOf(Ref<Case> In, Ref<At> Made);

/// <summary>That there is nothing to show for a case, since it cannot be or the fact is there already.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsIdle(Ref<Case> In);

/// <summary>The clauses that find what a case is about.</summary>
[Fact(Combine.Union)] public readonly partial record struct FoundBy(Ref<Case> In, Ref<Clause> Clause);

[Fact(Combine.Union)] public readonly partial record struct ShownFor(Ref<Case> In, Ref<Goal> Goal);

/// <summary>That something was not shown.</summary>
[Fact(Combine.Any)] public readonly partial record struct Fails(Ref<Goal> Goal);

/// <summary>That a repeat finds the same without a rule.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsLeftOut(Ref<Clause> Clause);

/// <summary>That a repeat cannot find for itself what a rule takes over.</summary>
[Fact(Combine.Any)] public readonly partial record struct MustTakeOver(Ref<Clause> Clause);

/// <summary>The first rule of a repeat that it does not need.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstSpare(Ref<Turn> Step, Ref<Clause> Clause);

/// <summary>That rows must get their groups' fact from the groups.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsGroups(Ref<Grouping> Of);

/// <summary>That a repeat can go from row to row and needs no groups.</summary>
[Fact(Combine.Any)] public readonly partial record struct GoesByRows(Ref<Grouping> Of, Ref<Clause> Reader);

// Rules that are written anew.

/// <summary>That a case is to become a rule. If it is about groups, that is to be about their rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsToBeSaid(Ref<Case> In, Ref<Grouping>? By);

/// <summary>A row that such a rule may go over. All else is to be said by it.</summary>
[Fact(Combine.Any)] public readonly partial record struct Basis(Ref<Case> In, Ref<Grouping>? By, Ref<At> Row);

/// <summary>How long a term is if it is said by the row, itself and at best by another one that is the same.</summary>
[Fact(Combine.Min)] public readonly partial record struct OwnCost(Ref<Basis> By, Ref<At> At, int Cost);

[Fact(Combine.Min)] public readonly partial record struct Cost(Ref<Basis> By, Ref<At> At, int Least);

[Fact(Combine.Union)] public readonly partial record struct CanSayItself(Ref<Basis> By, Ref<At> At);

[Fact(Combine.Union)] public readonly partial record struct CanSay(Ref<Basis> By, Ref<At> At);

/// <summary>The term that is written for another one.</summary>
[Fact(Combine.Min)] public readonly partial record struct IsSaidAs(Ref<Basis> By, Ref<At> At, Ref<At> Other);

/// <summary>A row whose group something is.</summary>
[Fact(Combine.Min)] public readonly partial record struct MemberOf(Ref<Basis> By, Ref<At> Group, Ref<At> Row);

[Fact(Combine.Union)] public readonly partial record struct IsGroupIn(Ref<Basis> By, Ref<At> Group);

/// <summary>A test of a case that is still there.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsTest(Ref<Case> In, int Depth, Ref<Placed> Step, Ref<At> At);

/// <summary>That the group of something gives the fact on.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsGiver(Ref<At> Group);

public enum TestKind
{
    /// <summary>A test as it is.</summary>
    Plain,

    /// <summary>That the fact of the groups is so of a row.</summary>
    OfRow,

    /// <summary>That something is the same as the term that is written for it.</summary>
    Same,
}

/// <summary>That something is to be the same as all that is the same in the case.</summary>
[Fact(Combine.Any)] public readonly partial record struct MustEqual(Ref<Basis> In, int Depth, Ref<Placed> Step, Ref<At> At);

[Fact(Combine.Union)] public readonly partial record struct IsUnasked(Ref<Basis> In, Ref<At> At);

/// <summary>A test of a rule that is written anew.</summary>
[Fact(Combine.Any)] public readonly partial record struct NewTest(Ref<Basis> In, TestKind Kind, int Depth, Ref<Placed> Step, Ref<At> At);

/// <summary>That something cannot be said by the row.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUnsaid(Ref<Basis> In);

/// <summary>That a rule asks for more than the fact of a row's group.</summary>
[Fact(Combine.Any)] public readonly partial record struct AsksMore(Ref<Basis> In);

[Fact(Combine.Any)] public readonly partial record struct AsksGroup(Ref<Basis> In);

/// <summary>The first row by which all of a case can be said.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstBasis(Ref<Case> In, Ref<Grouping>? By, Ref<Basis> Basis);

/// <summary>That a case can become a rule.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSayable(Ref<Case> In);

/// <summary>A rule that comes in the place of one that is left out.</summary>
/// <param name="About">What it makes the fact of.</param>
[Fact(Combine.Any)] public readonly partial record struct NewRule(Ref<Clause> For, Ref<Basis> By, Ref<At> About);

/// <summary>That a case of groups can become a rule about their rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsRowed(Ref<Case> In);
