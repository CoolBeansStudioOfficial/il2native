using System.Globalization;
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
    readonly Dictionary<string, Range<byte>> texts = [];
    readonly Dictionary<string, Ref<Shape>> shapes = [];
    readonly Dictionary<string, Ref<Kept>> kept = [];
    readonly Dictionary<FactPlace, Ref<FactPlace>> places = [];
    int most = 8;

    /// <summary>The kernels that have these bodies.</summary>
    public Kernels Kernels { get; } = new();

    /// <summary>Everything that is computed, with what it is called if it has a name or is a constant.</summary>
    readonly List<(Quantity Quantity, string Text)> quantities = [];
    readonly List<Effect> effects = [];

    public Ref<Quantity> Add(Quantity quantity, string text = "")
    {
        quantities.Add((quantity with { Text = Text(text) }, text));
        most = Math.Max(most, quantity.Size);
        return input.Quantity.Add(quantities[^1].Quantity);
    }

    public Ref<Effect> Add(Effect effect)
    {
        effects.Add(effect);
        return input.Effect.Add(effect);
    }

    public TableBuilder<Block> Blocks => input.Block;

    public (Quantity Quantity, string Text) this[Ref<Quantity> quantity] => quantities[quantity.Index];

    public Effect this[Ref<Effect> effect] => effects[effect.Index];

    /// <summary>Adds a body, and returns it and its number.</summary>
    public (Ref<Body> Body, int Number) Add(KernelWriter writer, Target target, bool isFunction, bool mayBeVectors)
    {
        writers.Add(writer);
        return (input.Body.Add(new(target, isFunction, mayBeVectors, Range<Slot>.Empty)), writers.Count - 1);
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

    Range<byte> Text(string text) => text.Length == 0 ? Range<byte>.Empty : texts.TryGetValue(text, out var known) ? known : texts[text] = input.Bytes.AddRange(Encoding.UTF8.GetBytes(text));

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

    // What kernels read is known only after that, and their commands are made before. Until then a body's number stands for it.

    const int ColumnsFrom = -1_000_000;
    const int CountsFrom = -2_000_000;

    /// <summary>What kernels read that have some bodies, and look at some counts themselves.</summary>
    public static KernelReads ReadsOf(IEnumerable<KernelWriter> parts, IEnumerable<int> counts)
    {
        List<int> numbers = [.. parts.Select(p => p.Number).Distinct()];
        return new([.. numbers.Select(n => ColumnsFrom - n)], [.. numbers.Select(n => CountsFrom - n).Concat(counts).Distinct()]);
    }

    /// <summary>A command with what its kernel reads in place of the numbers of bodies.</summary>
    public string Finish(string command) => System.Text.RegularExpressions.Regex.Replace(command, @"\[[^\[\]]*-[12]\d{6}[^\[\]]*\]", list =>
    {
        var all = new SortedSet<int>();
        foreach (var number in list.Value.Trim('[', ']').Split(',').Select(n => int.Parse(n, CultureInfo.InvariantCulture)))
            if (number > ColumnsFrom) all.Add(number);
            else if (number > CountsFrom) all.UnionWith(ColumnsOf(writers[ColumnsFrom - number]));
            else all.UnionWith(CountsOf(writers[CountsFrom - number]));
        return $"[{string.Join(", ", all)}]";
    });

    IEnumerable<int> ColumnsOf(KernelWriter body) =>
        body.Lines.Reads.Concat(body.Lines.Sets.SelectMany(s => body.Recorder.Sets[s] is { Slots: >= 0 } set ? set.Held.Append(set.Slots) : [])).Concat(body.Lines.Functions.SelectMany(f => ColumnsOf(writers[f])));

    IEnumerable<int> CountsOf(KernelWriter body) => body.Lines.Counts.Concat(body.Lines.Functions.SelectMany(f => CountsOf(writers[f])));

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
        new Spelling(this, output, writers).All();
    }
}
