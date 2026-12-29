using Canopy.Compiler.Plan;
using BodyKind = Canopy.Compiler.Rules.BodyKind;

namespace Canopy.Compiler.Division;

/// <summary>Where a new fact is until it has a row: its columns, and the words that tell facts apart.</summary>
/// <param name="Depth">Where it says how deep the row is nested.</param>
/// <param name="Most">How deep it may be, or zero if whoever makes the row looks at that.</param>
sealed record FactRecord(IReadOnlyList<int> Columns, IReadOnlyList<int> Values, IReadOnlyList<int> Words, int Depth = 0, int Most = 0);

/// <summary>What all kernels of a division have in common.</summary>
/// <param name="storage">How each column is stored.</param>
sealed class KernelRecorder(Bodies bodies, Layouts layouts, IReadOnlyList<char> storage, Target target)
{
    readonly Dictionary<string, List<KernelWriter>> functions = [];
    readonly List<KernelWriter> finished = [];

    readonly Dictionary<TablePlace, int> placed = [];

    public Bodies Bodies => bodies;

    /// <summary>The number that expressions name the place of a table by, as it is now.</summary>
    /// <param name="learn">Says where it is, if nobody has asked before.</param>
    public int NumberOf(TablePlace place, Func<Placing> learn) => placed.TryGetValue(place, out var known) ? known : placed[place] = bodies.Expressions.Add(learn(), layouts, bodies);

    public Layouts Layouts => layouts;

    public Target Target => target;

    /// <summary>The row functions that kernels compute in place, as rules say. Others are called.</summary>
    public IReadOnlySet<string> InPlace { get; set; } = new HashSet<string>();

    /// <summary>The columns of starts whose places the runtime chooses.</summary>
    public HashSet<int> Indexes { get; } = [];

    /// <summary>The growing sets in which kernels look for something, by their numbers.</summary>
    public Dictionary<int, TableLayout> Sets { get; } = [];

    /// <summary>The row functions in the order of their ranks.</summary>
    public IReadOnlyList<KernelWriter> Functions => finished;

    /// <summary>How many row counts there are, once all is divided.</summary>
    public int Counts { get; set; }

    /// <summary>
    /// The columns that some body reads from memory. Numbers that bodies name for something else are among them too, so what is not here is read by none.
    /// </summary>
    public HashSet<int> Read { get; } = [];

    /// <summary>What kind of number each column has.</summary>
    public IEnumerable<Primitive> Columns => storage.Select((_, i) => StoredAs(i));

    /// <summary>For a repeat without rounds: where each of its facts is kept until it has a row.</summary>
    public IReadOnlyList<FactRecord> Records { get; set; } = [];

    public Primitive StoredAs(int column) => storage[column] switch { 'w' => Primitive.I64, 'b' or 's' => Primitive.U8, _ => Primitive.I32 };

    public bool IsWide(int column) => storage[column] == 'w';

    public bool IsText(int column) => storage[column] == 'b';

    /// <summary>What a body does, for a kernel or a part of one.</summary>
    /// <param name="changes">The columns that the kernel changes in any place, so that it matters when it reads them.</param>
    /// <param name="spreads">Which facts it lets spread, by their bits, and the number of each.</param>
    public KernelWriter Record(
        Func<KernelWriter, IReadOnlyList<Leaf>> body, IEnumerable<int>? changes = null, BodyKind of = BodyKind.Other, bool isPlain = false, IReadOnlyDictionary<int, (int Fact, Spreading Spreads)>? spreads = null)
    {
        bodies.Expressions.Learn(layouts.Contents);
        var writer = new KernelWriter(this, changes, of, isPlain, spreads);
        writer.Give(body(writer));
        writer.CloseLoops();
        return writer;
    }

    public KernelWriter Record(
        Action<KernelWriter> body, IEnumerable<int>? changes = null, BodyKind of = BodyKind.Other, bool isPlain = false, IReadOnlyDictionary<int, (int Fact, Spreading Spreads)>? spreads = null) => Record(
        w =>
        {
            body(w);
            return [];
        }, changes, of, isPlain, spreads);

    /// <summary>Records something only to look at it.</summary>
    public KernelWriter Try(Action<KernelWriter> body) => new KernelRecorder(new(), layouts, storage, target) { InPlace = InPlace }.Record(body);

    /// <summary>A row function, once for each choice of the facts its sets come from.</summary>
    public KernelWriter Function(Function function, IReadOnlyList<Value> arguments) =>
        Method(function.Name, [.. function.Parameters.Zip(arguments, (p, a) => (p.Type, a.Set))], layouts.Leaves(function.Result), (w, parameters) => w.Write(function, parameters));

    /// <summary>A row function that writes the bytes it describes.</summary>
    public KernelWriter Written(Description description, IReadOnlyList<Value> arguments) =>
        Method(description.Name, [.. description.Parameters.Zip(arguments, (p, a) => (p.Type, a.Set))], [], (w, parameters) =>
        {
            for (var i = 0; i < parameters.Count; i++) w.Define(description.Parameters[i].Id, parameters[i]);
            w.Write(0, description.Pieces);
        });

    /// <summary>The function that finds a member among the sorted members of a set.</summary>
    public KernelWriter Search(FactTable fact, IReadOnlyList<int> columns, string set) =>
        Method($"members of {fact.Name}", [(new SetType(fact.Columns[fact.Keys].Type), set), (fact.Columns[fact.Keys].Type, null)], [Primitive.Bool], (w, parameters) =>
            w.Return([w.IsAmong(new(fact.Columns[fact.Keys].Type, columns), parameters[0], parameters[1])]));

    /// <summary>What a kernel needs to know of where a table is.</summary>
    public readonly record struct TablePlace(TableLayout Layout, int Index, int Nesting, int First, int Count);

    public TablePlace PlaceOf(string table) => layouts.Tables[table] is var layout ? new(layout, layout.Index, layout.Nesting, layout.First, layout.Count) : default;

    KernelWriter Method(string name, IReadOnlyList<(PlanType Type, string? Set)> parameters, IReadOnlyList<Primitive> results, Action<KernelWriter, IReadOnlyList<Value>> write)
    {
        var key = $"{name} {string.Join(",", parameters.Select(p => p.Set))}";
        if (!functions.TryGetValue(key, out var known)) functions.Add(key, known = []);

        // Where a fact is may have changed since.
        if (known.FirstOrDefault(f => f.Tables.All(r => r.Value == PlaceOf(r.Key))) is { } same) return same;
        var writer = new KernelWriter(this, null, BodyKind.Other, false, null, results);
        List<Value> values = [.. parameters.Select((p, i) => new Value(p.Type, [.. layouts.Leaves(p.Type).Select((kind, j) => writer.Named($"p{i}_{j}", kind))], p.Set))];
        writer.Parameters = [.. parameters.SelectMany((p, i) => layouts.Leaves(p.Type).Select((kind, j) => new Spelled($"p{i}_{j}", kind)))];
        write(writer, values);
        writer.Rank = finished.Count;
        finished.Add(writer);
        known.Add(writer);
        return writer;
    }
}
