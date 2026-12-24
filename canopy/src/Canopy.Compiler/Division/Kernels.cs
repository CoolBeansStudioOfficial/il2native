using System.Text;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>What fills places of a frame, before it is in a table.</summary>
/// <param name="Numbers">What A to D are. A column that is not there is -1.</param>
sealed record Fill(Role Role, params IReadOnlyList<int> Numbers)
{
    public Traits Traits { get; init; }

    public Primitive Kind { get; init; }

    public IReadOnlyList<Spelled> Texts { get; init; } = [];

    public IReadOnlyList<CodeLine> Lines { get; init; } = [];

    public IReadOnlyList<Fill> Inner { get; init; } = [];

    /// <summary>What a body does.</summary>
    public static Fill Body(KernelWriter body, Role role = Role.Body, params IReadOnlyList<int> numbers) => new(role, numbers) { Lines = body.Lines.Code };

    /// <summary>A trait if something holds.</summary>
    public static Traits If(bool holds, Traits trait) => holds ? trait : Traits.None;
}

/// <summary>All kernels of a program, in the tables that Canopy's own rules read to write them.</summary>
sealed class Kernels
{
    readonly KernelWriting.Input input = new();
    readonly List<DividedKernels> divisions = [];
    readonly Dictionary<IReadOnlyList<ReadSpot>, Ref<Frame>> frames = [];
    readonly Dictionary<string, Range<byte>> texts = [];

    /// <summary>The kernels of a division, which can be added until all are written.</summary>
    public DividedKernels Begin(KernelRecorder recorder, int depth)
    {
        var result = new DividedKernels(recorder, depth);
        divisions.Add(result);
        return result;
    }

    /// <summary>Has the rules write all of them, once the lines of all bodies are there.</summary>
    public void Write(Bodies bodies)
    {
        if (divisions.All(d => d.Count == 0)) return;
        var only = input.Instruction.AddRange(new Instruction(Act.Blank, default, default, 0, Range<byte>.Empty, Range<Operand>.Empty, 0, 0));
        var fields = input.NumberOf.AddRange([.. Enumerable.Range(0, Roles.Index).Select(i => new NumberOf(i))]);
        foreach (var division in divisions.Where(d => d.Count > 0))
        {
            var recorder = division.Recorder;
            var functions = input.Filler.Reserve(recorder.Functions.Count);
            var whole = input.Divided.Add(new(recorder.Target, input.StoredColumn.AddRange([.. recorder.Columns.Select((c, i) => new StoredColumn(c, recorder.Indexes.Contains(i)))]), functions, fields));
            var number = 0;
            foreach (var kernel in division.All()) Add(whole, number++, kernel, input.Filler.Reserve(1)[0], division.Depth);
            for (var i = 0; i < functions.Count; i++) Add(whole, i, FunctionOf(recorder.Functions[i]), functions[i], division.Depth);
            Add(whole, 0, new(Role.Ending), input.Filler.Reserve(1)[0], 0);
        }

        var result = KernelWriting.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var left = output.Cpu.Span;
        foreach (var division in divisions.Where(d => d.Count > 0))
        {
            var end = left.IndexOf((byte)0);
            division.Text = Encoding.UTF8.GetString(left[..end]);
            left = left[(end + 1)..];
        }

        void Add(Ref<Divided> whole, int number, Fill fill, Ref<Filler> place, int depth)
        {
            input.Filler[place] = Row(whole, fill, 0, null, Inside(whole, fill.Inner, place));
            input.Kernel.Add(new(whole, number, FrameOf(Frames.Cpu(fill.Role, depth)), place));
        }

        Range<Filler> Inside(Ref<Divided> whole, IReadOnlyList<Fill> inner, Ref<Filler> kernel)
        {
            if (inner.Count == 0) return Range<Filler>.Empty;
            var below = inner.Select(f => Inside(whole, f.Inner, kernel)).ToList();
            var counts = new int[Enum.GetValues<Role>().Length];
            return input.Filler.AddRange([.. inner.Select((f, i) => Row(whole, f, counts[(int)f.Role]++, kernel, below[i]))]);
        }

        Filler Row(Ref<Divided> whole, Fill fill, int place, Ref<Filler>? kernel, Range<Filler> inner)
        {
            int Number(int field) => field < fill.Numbers.Count ? fill.Numbers[field] : -1;
            var columns = 0;
            for (var field = 0; field < fill.Numbers.Count; field++)
                if (fill.Numbers[field] >= 0) columns |= Roles.ColumnsOf(fill.Role) & 1 << field;
            return new(
                whole, fill.Role, place, fill.Traits | Fill.If(place == 0, Traits.First) | Fill.If(fill.Kind == Primitive.Bool, Traits.Truth), Number(0), Number(1), Number(2), Number(3), columns, fill.Kind,
                input.Operand.AddRange([.. fill.Texts.Select(t => new Operand(Bytes(t.Text), t.Kind))]), Lines(fill.Lines, bodies), inner, kernel);
        }

        Ref<Frame> FrameOf(IReadOnlyList<ReadSpot> spots) => frames.TryGetValue(spots, out var known) ? known : frames[spots] = input.Frame.Add(new(input.Spot.AddRange(
            [.. spots.Select(s => new Spot(Bytes(s.Text), s.Filling, s.Depth, s.Outer, s.Inner, s.IsOfKernel, s.Section, s.Step, s.Level, s.Field, s.Mask, s.Value, only))])));
    }

    /// <summary>What a body does. The functions that it calls are numbered by division.</summary>
    Range<Instruction> Lines(IReadOnlyList<CodeLine> lines, Bodies bodies) => lines.Count == 0 ? Range<Instruction>.Empty : input.Instruction.AddRange([.. lines.Select(line => new Instruction(
        line.Do, line.Kind, line.From, line.Depth, Bytes(line.Result), line.Operands.Count == 0 ? Range<Operand>.Empty : input.Operand.AddRange([.. line.Operands.Select(o => new Operand(Bytes(o.Text), o.Kind))]),
        line.Do is Act.Call or Act.WriteCall ? bodies[line.A].Rank : line.A, line.B))]);

    Range<byte> Bytes(string text) => text.Length == 0 ? Range<byte>.Empty : texts.TryGetValue(text, out var known) ? known : texts[text] = input.Bytes.AddRange(Encoding.UTF8.GetBytes(text));

    static Fill FunctionOf(KernelWriter function) => new(Role.Function)
    {
        Traits = Fill.If(function.Results!.Count == 0, Traits.Writes) | Fill.If(function.Results.Count > 1, Traits.Several),
        Inner = [Fill.Body(function), .. function.Results.Select(kind => new Fill(Role.Result) { Kind = kind }), .. function.Parameters.Select(p => new Fill(Role.Parameter) { Kind = p.Kind, Texts = [p] })],
    };
}

/// <summary>The kernels of a pipeline that is divided for one back end.</summary>
/// <param name="depth">How deep their texts are in blocks.</param>
sealed class DividedKernels(KernelRecorder recorder, int depth)
{
    readonly List<Func<Fill>> kernels = [];

    public KernelRecorder Recorder => recorder;

    public int Depth => depth;

    public int Count => kernels.Count;

    /// <summary>What was written for them.</summary>
    public string Text { get; set; } = "";

    /// <summary>Adds a kernel. What fills its frame is asked for once the lines of all bodies are there.</summary>
    /// <param name="counts">The row counts that it looks at itself.</param>
    /// <returns>What it reads.</returns>
    public KernelReads Add(Func<Fill> kernel, IEnumerable<KernelWriter> bodies, params IEnumerable<int> counts)
    {
        kernels.Add(kernel);
        return recorder.Bodies.ReadsOf(bodies, counts);
    }

    public IEnumerable<Fill> All() => kernels.Select(k => k());
}
