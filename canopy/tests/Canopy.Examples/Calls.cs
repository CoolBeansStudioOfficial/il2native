namespace Canopy.Examples.Calls;

// Two problems over the call graph of a whole program: which methods can run, and which parameters own what they get.

[Table] public readonly partial record struct Class(Ref<Class>? Base);

[Table] public readonly partial record struct Code(int Token);

[Table] public readonly partial record struct Entry(Ref<Code> Method);

[Table] public readonly partial record struct DirectCall(Ref<Code> Caller, Ref<Code> Target);

[Table] public readonly partial record struct SlotCall(Ref<Code> Caller, Ref<Code> Slot);

[Table] public readonly partial record struct Creation(Ref<Code> Caller, Ref<Class> Class);

/// <summary>What a call of a slot runs if there is an object of the class.</summary>
[Table] public readonly partial record struct Override(Ref<Code> Slot, Ref<Class> Class, Ref<Code> Target);

[Fact(Combine.Any)] public readonly partial record struct Reached(Ref<Code> Method);

[Fact(Combine.Any)] public readonly partial record struct Called(Ref<Code> Slot);

[Fact(Combine.Any)] public readonly partial record struct Made(Ref<Class> Class);

[Repeat(BoundedBy = "call depth")]
static class Reaching
{
    [Rule] static Facts<Reached> Entries(Table<Entry> entries) =>
        from entry in entries select new Reached(entry.Method);

    [Rule] static Facts<Reached> Direct(Table<DirectCall> calls) =>
        from call in calls where call.Caller.Reached select new Reached(call.Target);

    [Rule] static Facts<Called> Slots(Table<SlotCall> calls) =>
        from call in calls where call.Caller.Reached select new Called(call.Slot);

    [Rule] static Facts<Made> Creations(Table<Creation> creations) =>
        from creation in creations where creation.Caller.Reached select new Made(creation.Class);

    // An object of a class is one of its base classes too.
    [Rule] static Facts<Made> Bases(Table<Class> classes) =>
        from c in classes.Rows where c.Made from above in c.Base select new Made(above);

    [Rule] static Facts<Reached> Overrides(Table<Override> overrides) =>
        from o in overrides where o.Slot.Called && o.Class.Made select new Reached(o.Target);
}

[Stage(
    Reads = [typeof(Class), typeof(Code), typeof(Entry), typeof(DirectCall), typeof(SlotCall), typeof(Creation), typeof(Override)],
    Rules = [typeof(Reaching)])]
static class ReachingStage;

[Pipeline(
    Inputs = [typeof(Class), typeof(Code), typeof(Entry), typeof(DirectCall), typeof(SlotCall), typeof(Creation), typeof(Override)],
    Stages = [typeof(ReachingStage)],
    Outputs = [typeof(Reached), typeof(Called), typeof(Made)])]
public static partial class Reachable;

/// <summary>A parameter, and whether its method itself keeps what it is given.</summary>
[Table] public readonly partial record struct Parameter(bool IsKept);

[Table] public readonly partial record struct Pass(Ref<Parameter> From, Ref<Parameter> To, int Distance);

[Fact(Combine.Any)] public readonly partial record struct Owned(Ref<Parameter> Parameter);

/// <summary>Solves ownership in rounds only.</summary>
[Repeat(BoundedBy = "call depth")]
static class Owning
{
    [Rule] static Facts<Owned> Kept(Table<Parameter> parameters) =>
        from p in parameters.Rows where p.IsKept select new Owned(p);

    [Rule] static Facts<Owned> Given(Table<Pass> passes) =>
        from pass in passes where pass.To.Owned select new Owned(pass.From);
}

[Stage(Reads = [typeof(Parameter), typeof(Pass)], Rules = [typeof(Owning)])]
static class OwningStage;

[Pipeline(Inputs = [typeof(Parameter), typeof(Pass)], Stages = [typeof(OwningStage)], Outputs = [typeof(Owned)])]
public static partial class OwnedInRounds;

/// <summary>The one parameter that a parameter follows in the tree: the furthest of those after it that it is given to.</summary>
[Fact(Combine.Max)] public readonly partial record struct Follows(Ref<Parameter> Parameter, Ref<Parameter> Above);

[Fact(Combine.Any)] public readonly partial record struct OwnedInTree(Ref<Parameter> Parameter);

static class Forest
{
    // A reference only to later rows can form no loop.
    [Rule] static Facts<Follows> Links(Table<Pass> passes) =>
        from pass in passes where pass.Distance > 0 select new Follows(pass.From, pass.To);
}

static class ForestOwning
{
    // Both answers are found for every parameter, and the one that its tree begins with selects between them.
    [Rule] static Facts<OwnedInTree> Down(Table<Parameter> parameters) =>
        from step in parameters.SolveDown(p => p.Follows, false, (p, isOwned) => isOwned || p.IsKept)
        where step.After
        select new OwnedInTree(step.Row);
}

/// <summary>What the tree leaves out, rounds add.</summary>
[Repeat(BoundedBy = "how often a chain of calls leaves the tree")]
static class RestOwning
{
    [Rule] static Facts<Owned> InTree(Table<OwnedInTree> owned) =>
        from o in owned select new Owned(o.Parameter);

    [Rule] static Facts<Owned> Given(Table<Pass> passes) =>
        from pass in passes where pass.To.Owned select new Owned(pass.From);
}

[Stage(Reads = [typeof(Parameter), typeof(Pass)], Rules = [typeof(Forest), typeof(ForestOwning), typeof(RestOwning)])]
static class ForestStage;

[Pipeline(Inputs = [typeof(Parameter), typeof(Pass)], Stages = [typeof(ForestStage)], Outputs = [typeof(Owned)])]
public static partial class OwnedByTree;

/// <summary>The first parameter of the group in which parameters are given to each other in a circle.</summary>
[Fact(Combine.Only)] public readonly partial record struct InGroup(Ref<Parameter> Parameter, Ref<Parameter> Group);

/// <summary>That one group gives to another. Between groups there are no circles.</summary>
[Fact(Combine.Any)] public readonly partial record struct GroupGives(Ref<Parameter> From, Ref<Parameter> To);

[Fact(Combine.Any)] public readonly partial record struct GroupKeeps(Ref<Parameter> Group);

[Fact(Combine.Any)] public readonly partial record struct GroupOwns(Ref<Parameter> Group);

static class Grouping
{
    [Rule] static Facts<InGroup> Groups(Table<Pass> passes) =>
        from member in passes.Collapse(pass => pass.From, pass => pass.To) select new InGroup(member.Row, member.Group);

    [Rule] static Facts<GroupKeeps> Keeps(Table<Parameter> parameters) =>
        from p in parameters.Rows where p.IsKept from g in p.InGroup select new GroupKeeps(g);

    [Rule] static Facts<GroupGives> Gives(Table<Pass> passes) =>
        from pass in passes
        from a in pass.From.InGroup
        from b in pass.To.InGroup
        where a != b
        select new GroupGives(a, b);

    [Rule] static Facts<Owned> Members(Table<Parameter> parameters) =>
        from p in parameters.Rows from g in p.InGroup where g.GroupOwns select new Owned(p);
}

[Repeat(BoundedBy = "the longest chain of groups")]
static class GroupsOwn
{
    [Rule] static Facts<GroupOwns> Kept(Table<GroupKeeps> kept) => from k in kept select new GroupOwns(k.Group);

    [Rule] static Facts<GroupOwns> Given(Table<GroupGives> gives) => from g in gives where g.To.GroupOwns select new GroupOwns(g.From);
}

[Stage(Reads = [typeof(Parameter), typeof(Pass)], Rules = [typeof(Grouping), typeof(GroupsOwn)])]
static class GroupStage;

/// <summary>Solves ownership over collapsed call groups.</summary>
[Pipeline(Inputs = [typeof(Parameter), typeof(Pass)], Stages = [typeof(GroupStage)], Outputs = [typeof(Owned)])]
public static partial class OwnedByGroup;
