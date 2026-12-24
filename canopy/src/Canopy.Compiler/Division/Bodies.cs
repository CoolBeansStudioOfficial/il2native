using System.Text;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>
/// What all kernels and row functions of a program do, in the tables that Canopy's own rules read. They find the lines of all of them at
/// once.
/// </summary>
sealed class Bodies
{
    readonly BodyLowering.Input input = new();
    readonly List<KernelWriter> writers = [];
    readonly Dictionary<string, Ref<Shape>> shapes = [];
    readonly Dictionary<string, Ref<Kept>> kept = [];
    readonly Dictionary<FactPlace, Ref<FactPlace>> places = [];
    int most = 8;

    /// <summary>The kernels that have these bodies.</summary>
    public Kernels Kernels { get; } = new();

    /// <summary>What each body reads and which row counts it looks at, with what the functions that it calls do, by its number.</summary>
    ILookup<int, int> columns = Array.Empty<int>().ToLookup(n => n), counts = Array.Empty<int>().ToLookup(n => n);

    /// <summary>Everything that is computed, and the names and constants among that.</summary>
    readonly List<Recorded> quantities = [];
    readonly List<string> said = [];
    readonly Dictionary<string, Ref<Said>> saidBy = [];
    readonly List<Effect> effects = [];

    public Ref<Recorded> Add(Recorded quantity, string text = "")
    {
        quantities.Add(quantity with { Order = quantities.Count, Said = text.Length == 0 ? null : Say(text) });
        most = Math.Max(most, quantity.Size);
        return input.Recorded.Add(quantities[^1]);
    }

    Ref<Said> Say(string text)
    {
        if (saidBy.TryGetValue(text, out var known)) return known;
        said.Add(text);
        return saidBy[text] = input.Said.Add(new(input.Bytes.AddRange(Encoding.UTF8.GetBytes(text))));
    }

    /// <summary>What a name or a constant is.</summary>
    public string TextOf(Ref<Said>? one) => one is null ? "" : said[one.Index];

    public Ref<Effect> Add(Effect effect)
    {
        effects.Add(effect);
        return input.Effect.Add(effect);
    }

    public TableBuilder<Block> Blocks => input.Block;

    public Recorded this[Ref<Recorded> quantity] => quantities[quantity.Index];

    public Effect this[Ref<Effect> effect] => effects[effect.Index];

    /// <summary>Adds a body, and returns it and its number.</summary>
    public (Ref<Body> Body, int Number) Add(KernelWriter writer, Target target, bool isFunction, bool mayBeVectors)
    {
        writers.Add(writer);
        return (input.Body.Add(new(writers.Count - 1, target, isFunction, mayBeVectors, Range<Slot>.Empty)), writers.Count - 1);
    }

    /// <summary>The body with a number.</summary>
    public KernelWriter this[int number] => writers[number];

    /// <summary>Some functions and all that they call, each after those that it calls.</summary>
    public IReadOnlyList<KernelWriter> CalledBy(IEnumerable<int> functions)
    {
        var all = new HashSet<int>();
        var left = new Stack<int>(functions);
        while (left.TryPop(out var one))
            if (all.Add(one))
                foreach (var other in writers[one].Lines.Functions) left.Push(other);
        return [.. all.Select(f => writers[f]).OrderBy(f => f.Rank)];
    }

    public Ref<Shape> Shape(Grouped form, IReadOnlyList<Primitive> leaves)
    {
        var key = $"{form} {string.Join(' ', leaves)}";
        return shapes.TryGetValue(key, out var known) ? known : shapes[key] = input.Shape.Add(new(form, input.LeafKind.AddRange([.. leaves.Select(k => new LeafKind(k))])));
    }

    public Ref<Kept> Kept(Storing form, IReadOnlyList<KeptColumn> columns)
    {
        var key = $"{form} {string.Join(' ', columns.Select(c => $"{c.Column}{c.Stored}{c.IsText}"))}";
        return kept.TryGetValue(key, out var known) ? known : kept[key] = input.Kept.Add(new(form, input.KeptColumn.AddRange([.. columns])));
    }

    public Ref<FactPlace> Place(FactPlace place) => places.TryGetValue(place, out var known) ? known : places[place] = input.FactPlace.Add(place);

    // What kernels read is known only after that, and their commands are made before.

    /// <summary>What kernels read that have some bodies, and look at some counts themselves.</summary>
    public KernelReads ReadsOf(IEnumerable<KernelWriter> parts, IEnumerable<int> counts)
    {
        List<KernelWriter> all = [.. parts.Distinct()];
        return new(new(all, ColumnsOf, []), new(all, CountsOf, counts));
    }

    IEnumerable<int> ColumnsOf(KernelWriter body) => columns[body.Number];

    IEnumerable<int> CountsOf(KernelWriter body) => counts[body.Number];

    /// <summary>Has the rules find what every body does, line by line, and write the kernels.</summary>
    public void Lower()
    {
        if (writers.Count == 0) return;
        FindLines();
        Kernels.Write(this);
    }

    void FindLines()
    {

        // No quantity has more steps than eight for each leaf and some more, and no line more pieces than two for each operand.
        var slots = input.Slot.AddRange([.. Enumerable.Range(0, 8 * most + 32).Select(i => new Slot(i))]);
        foreach (var writer in writers) input.Body[writer.Body] = input.Body[writer.Body] with { Slots = slots };
        var result = BodyLowering.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        columns = output.BodyReads.ToLookup(r => r.Body.Index, r => r.Column);
        counts = output.BodyCounts.ToLookup(c => c.Body.Index, c => c.Rows);
        new Spelling(this, output, writers).All();
    }
}
