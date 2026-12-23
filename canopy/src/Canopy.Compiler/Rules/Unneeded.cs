namespace Canopy.Compiler.Rules;

/// <summary>A step that makes an output.</summary>
[Table] public readonly partial record struct Final(Ref<Equation> Step);

/// <summary>That something in the end needs a step.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOfUse(Ref<Equation> Step);

/// <summary>Finds the steps that something in the end needs.</summary>
[Stage(Reads = [typeof(Equation), typeof(Need), typeof(Final)], Rules = [typeof(BeingOfUse)])]
public static class LeavingUnneeded;

[Repeat(BoundedBy = "how many steps need each other in a row")]
static class BeingOfUse
{
    [Rule] static Facts<IsOfUse> InTheEnd(Table<Final> all) => from one in all select new IsOfUse(one.Step);

    [Rule] static Facts<IsOfUse> Before(Table<Need> needs) => from need in needs where need.Step.IsOfUse select new IsOfUse(need.For);
}

[Pipeline(Inputs = [typeof(Equation), typeof(Need), typeof(Final)], Stages = [typeof(LeavingUnneeded)], Outputs = [typeof(IsOfUse)])]
public static partial class UseFinding;
