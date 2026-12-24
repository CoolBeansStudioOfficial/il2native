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

    /// <summary>Everything that is computed, what is called or is a number among that, and for expressions their numbers.</summary>
    readonly List<Recorded> quantities = [];
    readonly List<Ref<Recorded>> recorded = [];
    readonly List<string> texts = [];
    readonly List<int> asked = [];
    readonly Dictionary<(int Setting, int Expression), Ref<Recorded>> askedBefore = [];
    readonly List<Effect> effects = [];

    public Bodies() => Expressions = new(input);

    /// <summary>The expressions that kernels ask for.</summary>
    public Expressions Expressions { get; }

    public Ref<Recorded> Add(Recorded quantity, string text = "", int expression = -1)
    {
        quantities.Add(quantity with { Order = quantities.Count });
        texts.Add(text);
        asked.Add(expression);
        most = Math.Max(most, quantity.Size);
        recorded.Add(input.Recorded.Add(quantities[^1]));
        return recorded[^1];
    }

    /// <summary>The value of an expression with what is around it.</summary>
    /// <param name="expression">Its number.</param>
    public Ref<Recorded> Ask(Ref<Body> body, Around around, int expression, Ref<Shape>? shape, int size, Primitive kind)
    {
        var setting = Expressions.Add(around, body, quantities.Count);
        return askedBefore.TryGetValue((setting.Index, expression), out var known) ? known : askedBefore[(setting.Index, expression)] = Add(
            new(body, 0, QuantityKind.Named, shape, size, kind, 0, null, null, null, null, null, null, null, setting, null), expression: expression);
    }

    /// <summary>What a name or a constant is.</summary>
    public string TextOf(Ref<Name>? one) => one is null ? "" : Expressions.Names[one.Index];

    /// <summary>What the leaves of a type are together, or null if it has only one.</summary>
    public Ref<Shape>? ShapeOf(PlanType type, Layouts layouts)
    {
        var form = type switch
        {
            OptionalType { Of: RefType } => Grouped.Reference,
            OptionalType optional => layouts.Structure(optional.Of) is null ? Grouped.Optional : Grouped.OptionalStruct,
            _ => layouts.Structure(type) is null ? Grouped.Plain : Grouped.Struct,
        };
        var leaves = layouts.Leaves(type);
        return form == Grouped.Plain && leaves.Count == 1 ? null : Shape(form, leaves);
    }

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
        // Names have their places in the order of all of them, and so everything that has one gets it now.
        var nodes = Expressions.Fill(texts.Where(text => text.Length > 0));
        for (var i = 0; i < quantities.Count; i++)
            if (texts[i].Length > 0 || asked[i] >= 0)
                input.Recorded[recorded[i]] = quantities[i] with { Said = texts[i].Length > 0 ? Expressions.NameOf(texts[i]) : null, Node = asked[i] >= 0 ? nodes[asked[i]] : null };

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
