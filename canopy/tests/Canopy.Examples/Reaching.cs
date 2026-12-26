namespace Canopy.Examples.Reaching;

// A closure: which places can be reached from which. A processor finds it with a command before the loop of its rounds, and a card inside the
// kernel that lets facts spread; a repeat that is divided in neither way makes the facts as any other does.

[Table] public readonly partial record struct Way(int From, int To);

[Fact(Combine.Any)] public readonly partial record struct Path(int From, int To);

[Repeat(BoundedBy = "the longest path")]
static class Reaching
{
    [Rule] static Facts<Path> First(Table<Way> ways) => from way in ways select new Path(way.From, way.To);

    [Rule] static Facts<Path> Further(Table<Path> paths, Table<Way> ways) => from path in paths join way in ways on path.To equals way.From select new Path(path.From, way.To);
}

[Stage(Reads = [typeof(Way)], Rules = [typeof(Reaching)])]
public static class Reached;

[Pipeline(Inputs = [typeof(Way)], Stages = [typeof(Reached)], Outputs = [typeof(Path)])]
public static partial class Paths;
