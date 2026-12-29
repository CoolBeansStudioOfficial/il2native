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
    readonly Dictionary<Ref<Kept>, IReadOnlyList<int>> columnsOf = [];
    readonly Dictionary<FactPlace, Ref<FactPlace>> places = [];
    int most = 8;

    /// <summary>The kernels that have these bodies.</summary>
    public Kernels Kernels { get; }

    /// <summary>What each body reads and which row counts it looks at, with what the functions that it calls do, by its number.</summary>
    ILookup<int, int> columns = Array.Empty<int>().ToLookup(n => n), counts = Array.Empty<int>().ToLookup(n => n);

    /// <summary>Everything that is computed, what is called or is a number among that, and for expressions their numbers.</summary>
    readonly List<Recorded> quantities = [];
    readonly List<Ref<Recorded>> recorded = [];
    readonly List<string> texts = [];
    readonly List<int> asked = [];
    readonly Dictionary<(int Setting, int Expression), Ref<Recorded>> askedBefore = [];
    readonly List<SaidEffect> effects = [];

    public Bodies(IReadOnlyList<Rules.Chosen>? measured = null)
    {
        Kernels = new(measured ?? Measured.All);
        Expressions = new(input);
    }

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
    public Ref<Recorded> Ask(Ref<SaidBody> body, Around around, int expression, Ref<Shape>? shape, int size, Primitive kind)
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
        var optional = type as OptionalType;
        var (isStruct, leaves) = (layouts.Structure(optional?.Of ?? type) is not null, layouts.Leaves(type));
        return optional is null && !isStruct && leaves.Count == 1 ? null : Shape(leaves, optional is not null, optional?.Of is RefType, isStruct);
    }

    public Ref<SaidEffect> Add(SaidEffect effect)
    {
        effects.Add(effect);
        return input.SaidEffect.Add(effect);
    }

    public TableBuilder<SaidBlock> Blocks => input.SaidBlock;

    public Recorded this[Ref<Recorded> quantity] => quantities[quantity.Index];


    /// <summary>Adds a body, and returns it and its number.</summary>
    public (Ref<SaidBody> Body, int Number) Add(KernelWriter writer, Target target, bool isFunction, BodyKind of, bool isPlain)
    {
        writers.Add(writer);
        return (input.SaidBody.Add(new(writers.Count - 1, target, isFunction, of, isPlain)), writers.Count - 1);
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

    public Ref<Shape> Shape(IReadOnlyList<Primitive> leaves, bool isOptional = false, bool isOfReference = false, bool isStruct = false)
    {
        var key = $"{isOptional} {isOfReference} {isStruct} {string.Join(' ', leaves)}";
        return shapes.TryGetValue(key, out var known) ? known : shapes[key] = input.Shape.Add(new(isOptional, isOfReference, isStruct, input.LeafKind.AddRange([.. leaves.Select(k => new LeafKind(k))])));
    }

    public Ref<Kept> Kept(Storing form, IReadOnlyList<KeptColumn> columns)
    {
        var key = $"{form} {string.Join(' ', columns.Select(c => $"{c.Column}{c.Stored}{c.IsText}"))}";
        if (kept.TryGetValue(key, out var known)) return known;
        var added = kept[key] = input.Kept.Add(new(form, input.KeptColumn.AddRange([.. columns])));
        columnsOf[added] = form == Storing.Leaves ? [.. columns.Select(c => c.Column)] : [];
        return added;
    }

    /// <summary>The columns that have the leaves of a value as they are, or none if it is kept in another way.</summary>
    public IReadOnlyList<int> ColumnsOf(Ref<Kept> of) => columnsOf[of];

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

    /// <summary>The columns by which kernels of the CPU know what rows were put into, in the order in which the rules have them, and what they have beside the keys.</summary>
    readonly List<int> lookups = [];
    readonly Dictionary<int, int> beside = [];

    /// <summary>Says that a command puts rows where their keys find them.</summary>
    /// <param name="at">Its place among all commands.</param>
    /// <returns>The column that it has to keep in place of the rows, or -1. That is known once all kernels are.</returns>
    public FoundLater AddLookup(int start, int at)
    {
        lookups.Add(start);
        input.SaidLookup.Add(new(start, at));
        return new(() => beside.GetValueOrDefault(start, -1));
    }

    /// <summary>Says that nothing changes a column after a command.</summary>
    public void AddSteady(int column, int from) => input.SteadyColumn.Add(new(column, from));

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
        input.Digits.Add(new(0, input.Slot.AddRange([.. Enumerable.Range(0, 8 * most + 32).Select(i => new Slot(i))])));
        var result = OwnRules.Finish(options => BodyLowering.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        columns = output.BodyReads.ToLookup(r => r.Body.Index, r => r.Column);
        counts = output.BodyCounts.ToLookup(c => c.Body.Index, c => c.Rows);
        foreach (var one in output.KeepsBeside) beside.Add(lookups[one.In.Index], one.Column);
        new Spelling(this, output, writers).All();
    }
}
