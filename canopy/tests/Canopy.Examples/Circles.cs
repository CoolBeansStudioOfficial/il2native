namespace Canopy.Examples;

[Table] public readonly partial record struct Leg(int From, int To);
[Table] public readonly partial record struct Bend(int From, int To);
[Table] public readonly partial record struct Home(int From, int To);

[Fact(Combine.Any)] public readonly partial record struct Triangle(int A, int B);

/// <summary>Joins in a circle: each row meets whichever of the other two tables has fewer rows for it first.</summary>
public static class Circles
{
    [Rule]
    static Facts<Triangle> Closed(Table<Leg> legs, Table<Bend> bends, Table<Home> homes) =>
        from p in legs
        join q in bends on p.To equals q.From
        join r in homes on new { End = q.To, Start = p.From } equals new { End = r.From, Start = r.To }
        select new Triangle(p.From, q.To);
}

[Stage(Reads = [typeof(Leg), typeof(Bend), typeof(Home)], Rules = [typeof(Circles)])]
public static class CircleFinding;

[Pipeline(Inputs = [typeof(Leg), typeof(Bend), typeof(Home)], Stages = [typeof(CircleFinding)], Outputs = [typeof(Triangle)])]
public static partial class CirclesFound;
