using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Cpu;

/// <summary>The CPU back end's kernels and row functions, as C# over columns.</summary>
/// <param name="storage">How each column is stored.</param>
sealed class CSharpKernels(Layouts layouts, IReadOnlyList<char> storage)
{
    readonly IReadOnlyList<char> storage = storage;
    readonly Dictionary<(string, string), CSharpFunction> functions = [];
    readonly StringBuilder text = new();
    int count;

    /// <summary>The methods, named K0, K1 and so on.</summary>
    public string Text => text.ToString();

    /// <summary>Adds a kernel, and returns the columns and the row counts it reads.</summary>
    /// <param name="isUpdate">Whether it changes columns that exist already, in any place.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) Add(Action<KernelWriter> body, IReadOnlyList<int> writes, bool isUpdate = false)
    {
        var writer = new CSharpWriter(layouts, this);
        body(writer);
        text.Append($"static void K{count++}({Columns} c, int from, int to, global::Canopy.Cpu.CpuRows o)\n{{\n    unchecked\n    {{\n");
        Name(text, writer.OwnReads.Concat(writes));
        foreach (var array in writer.Arrays) text.Append("        ").Append(array).Append('\n');
        text.Append("        var i = from;\n");
        if (!isUpdate && Vectors(body) is { } lines)
        {
            text.Append("        for (; i <= to - global::System.Numerics.Vector<int>.Count; i += global::System.Numerics.Vector<int>.Count)\n        {\n");
            foreach (var line in lines) text.Append("            ").Append(line).Append('\n');
            text.Append("        }\n\n");
        }

        text.Append("        for (; i < to; i++)\n        {\n");
        foreach (var line in writer.Body) text.Append("            ").Append(line).Append('\n');
        if (writer.CanStop) text.Append("            Next:;\n");
        text.Append("        }\n");
        foreach (var line in writer.Endings) text.Append("        ").Append(line).Append('\n');
        text.Append("    }\n}\n");
        return (writer.Reads, writer.Counts);
    }

    /// <summary>Adds a kernel that goes over the rows of several parts, one part after another.</summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddSweep(
        IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<int> marks, bool isCount)
    {
        var writers = parts.Select(p =>
        {
            var writer = new CSharpWriter(layouts, this);
            p.Body(writer);
            return writer;
        }).ToList();
        text.Append($"static void K{count++}({Columns} c, int from, int to, global::Canopy.Cpu.CpuRows o)\n{{\n    unchecked\n    {{\n");
        Name(text, writers.SelectMany(w => w.OwnReads).Concat(marks));
        text.Append("        var before = 0;\n        int end;\n");
        if (isCount) text.Append("        var number = 0;\n");
        for (var i = 0; i < parts.Count; i++)
        {
            text.Append($"        end = global::System.Math.Min(to - before, c.Rows({parts[i].Rows}));\n");
            text.Append("        for (var i = global::System.Math.Max(from - before, 0); i < end; i++)\n        {\n");
            foreach (var line in writers[i].Body) text.Append("            ").Append(line).Append('\n');
            text.Append("        }\n\n");
            if (isCount) text.Append($"        if (number != 0) global::System.Threading.Interlocked.Add(ref c{marks[0]}[{i}], number);\n        number = 0;\n");
            text.Append($"        before += c.Rows({parts[i].Rows});\n");
        }

        text.Append("    }\n}\n");
        return ([.. writers.SelectMany(w => w.Reads).Distinct()], [.. writers.SelectMany(w => w.Counts).Concat(parts.Select(p => p.Rows)).Distinct()]);
    }

    static Dictionary<int, (int Fact, Spreading Spreads)> Numbered(IReadOnlyList<Spreading> facts) =>
        facts.Select((f, i) => (f, i)).ToDictionary(p => p.f.Known, p => (p.f.Uses.Count == 0 ? -1 : p.i, p.f));

    void Declare(IEnumerable<int> columns, IReadOnlyList<Spreading> facts)
    {
        text.Append($"static void K{count++}({Columns} c, int from, int to, global::Canopy.Cpu.CpuRows o)\n{{\n    unchecked\n    {{\n");
        Name(text, columns.Concat(facts.Select(f => f.Known)).Concat(facts.Select(f => f.Words).Where(w => w >= 0)));
        foreach (var fact in facts) text.Append($"        var n{fact.Known} = c.Rows({fact.Rows});\n");
    }

    /// <summary>Adds a kernel that marks what is so before anything spreads.</summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddFirst(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<Spreading> facts)
    {
        var spreads = Numbered(facts);
        var writers = parts.Select(p =>
        {
            var writer = new CSharpWriter(layouts, this) { Spreads = spreads };
            p.Body(writer);
            return writer;
        }).ToList();
        Declare(writers.SelectMany(w => w.OwnReads), facts);
        text.Append("        var before = 0;\n        int end;\n");
        for (var i = 0; i < parts.Count; i++)
        {
            text.Append($"        end = global::System.Math.Min(to - before, c.Rows({parts[i].Rows}));\n        for (var i = global::System.Math.Max(from - before, 0); i < end; i++)\n        {{\n");
            foreach (var line in writers[i].Body) text.Append("            ").Append(line).Append('\n');
            text.Append($"        }}\n\n        before += c.Rows({parts[i].Rows});\n");
        }

        text.Append("    }\n}\n");
        return ([.. writers.SelectMany(w => w.Reads).Distinct()], [.. writers.SelectMany(w => w.Counts).Concat(parts.Select(p => p.Rows)).Concat(facts.Select(f => f.Rows)).Distinct()]);
    }

    /// <summary>Adds a kernel that goes on with one fact after another until none is left, or until it has looked at enough rows.</summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddPush(IReadOnlyList<Spreading> facts)
    {
        var spreads = Numbered(facts);
        var writers = facts.SelectMany(f => f.Uses).Where(u => u.Body is not null).ToDictionary(u => u, use =>
        {
            var writer = new CSharpWriter(layouts, this) { Spreads = spreads };
            use.Body!(writer);
            return writer;
        });
        List<int> lists = [.. facts.SelectMany(f => f.Uses).SelectMany(u => new[] { u.Start, u.Members }).Where(c => c >= 0)];
        Declare(writers.Values.SelectMany(w => w.OwnReads).Concat(lists), facts);
        text.Append("        while (o.Spread.Left > 0 && o.Spread.Take(out var fact, out var row))\n        {\n            switch (fact)\n            {\n");
        for (var i = 0; i < facts.Count; i++)
        {
            if (facts[i].Uses.Count == 0) continue;
            text.Append($"                case {i}:\n");
            foreach (var use in facts[i].Uses)
            {
                var value = use.Members < 0 ? "row" : $"c{use.Members}[at]";
                text.Append(use.Start < 0
                    ? "                {\n                    var at = row;\n                    o.Spread.Left--;\n"
                    : $"                for (int at = c{use.Start}[row], end = c{use.Start}[row + 1]; at < end; at++)\n                {{\n                    o.Spread.Left--;\n");
                if (use.Target >= 0)
                {
                    text.Append($"                    o.Spread.Reach(c{use.Target}, n{use.Target}, {spreads[use.Target].Fact}, {value});\n");
                }
                else
                {
                    text.Append($"                    var i = {value};\n");
                    foreach (var line in writers[use].Body) text.Append("                    ").Append(line).Append('\n');
                }

                text.Append("                }\n\n");
            }

            text.Append("                break;\n");
        }

        text.Append("            }\n        }\n    }\n}\n");
        return ([.. writers.Values.SelectMany(w => w.Reads).Concat(lists).Distinct()], [.. writers.Values.SelectMany(w => w.Counts).Concat(facts.Select(f => f.Rows)).Distinct()]);
    }

    /// <summary>
    /// Adds a merged kernel. Its body makes rows by giving a list of values for the columns that are written, inside
    /// whatever loops it began.
    /// </summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddStream(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, IReadOnlyList<int> changes)
    {
        var writer = new CSharpWriter(layouts, this);
        writer.Make(body(writer), writes);
        writer.CloseLoops();
        text.Append($"static void K{count++}({Columns} c, int from, int to, global::Canopy.Cpu.CpuRows o)\n{{\n    unchecked\n    {{\n");
        Name(text, writer.OwnReads.Concat(changes));
        foreach (var array in writer.Arrays) text.Append("        ").Append(array).Append('\n');
        for (var i = 0; i < writes.Count; i++) text.Append($"        var o{i} = o.{Accessor(writes[i])}({i});\n");
        text.Append("        var made = 0;\n        for (var i = from; i < to; i++)\n        {\n");
        foreach (var line in writer.Body) text.Append("            ").Append(line).Append('\n');
        text.Append("        }\n\n        o.Count = made;\n");
        foreach (var line in writer.Endings) text.Append("        ").Append(line).Append('\n');
        text.Append("    }\n}\n");
        return (writer.Reads, writer.Counts);
    }

    /// <summary>
    /// Adds a kernel of the general form. Its body goes over one row, or over the range of one, and changes the leaves
    /// that are carried.
    /// </summary>
    /// <param name="carried">The kinds of what is carried from outside, and how each begins at the very first row.</param>
    /// <param name="writes">The columns of each result, null for one that writes bytes, or none for one that stores its rows itself.</param>
    /// <param name="stored">The columns that results store themselves.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddAlong(
        IReadOnlyList<Primitive> carried, Func<KernelWriter, IReadOnlyList<Leaf>> begin, Action<CSharpWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<IReadOnlyList<int>?> writes, IReadOnlyCollection<int> stored)
    {
        var writer = new CSharpWriter(layouts, this);
        var starts = new CSharpWriter(layouts, this);
        var first = begin(starts);
        var variables = carried.Select((kind, i) => new Leaf($"s{i}", kind)).ToList();
        body(writer, variables);
        writer.CloseLoops();
        text.Append($"static void K{count++}({Columns} c, int from, int to, global::Canopy.Cpu.CpuRows o)\n{{\n    unchecked\n    {{\n");
        Name(text, writer.OwnReads.Concat(starts.OwnReads).Concat(stored));
        foreach (var array in writer.Arrays) text.Append("        ").Append(array).Append('\n');
        for (var r = 0; r < writes.Count; r++)
        {
            if (writes[r] is not { } columns)
            {
                text.Append($"        var w{r} = o.Written[{r}];\n");
                continue;
            }

            // Its rows are put where they belong, and not one after another.
            if (columns.Count == 0) continue;
            text.Append($"        var r{r} = o.Results[{r}];\n        var made{r} = 0;\n");
            for (var i = 0; i < columns.Count; i++) text.Append($"        var r{r}_{i} = r{r}.{Accessor(columns[i])}({i});\n");
        }

        for (var i = 0; i < carried.Count; i++) text.Append($"        var s{i} = {CSharpWriter.Unpacked($"o.Carried[{i}]", carried[i])};\n");
        if (first.Count > 0)
        {
            text.Append("        if (from == 0)\n        {\n");
            foreach (var line in starts.Body) text.Append("            ").Append(line).Append('\n');
            for (var i = 0; i < first.Count; i++) text.Append($"            s{i} = {first[i].Text};\n");
            text.Append("        }\n\n");
        }

        text.Append("        for (var i = from; i < to; i++)\n        {\n");
        foreach (var line in writer.Body) text.Append("            ").Append(line).Append('\n');
        text.Append("        }\n\n");
        for (var i = 0; i < carried.Count; i++) text.Append($"        o.Carried[{i}] = {CSharpWriter.Packed(variables[i])};\n");
        for (var r = 0; r < writes.Count; r++)
            if (writes[r] is { Count: > 0 })
                text.Append($"        r{r}.Count = made{r};\n");
        foreach (var line in writer.Endings) text.Append("        ").Append(line).Append('\n');
        text.Append("    }\n}\n");
        return ([.. writer.Reads.Concat(starts.Reads).Distinct()], [.. writer.Counts.Concat(starts.Counts).Distinct()]);
    }

    /// <summary>
    /// Adds a kernel that solves rows from their parents'. See <see cref="Canopy.Compiler.Division"/>'s command Climb.
    /// </summary>
    /// <param name="begin">What a row without a parent gets.</param>
    /// <param name="step">What is known after a row, from what is known before it. Stores what is wanted of both.</param>
    /// <param name="known">The columns of what is known after each row, which its children read.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddClimb(
        int link, int done, IReadOnlyList<int> known, IReadOnlyList<int> writes, IReadOnlyList<Primitive> kinds,
        Func<KernelWriter, IReadOnlyList<Leaf>> begin, Func<KernelWriter, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>> step)
    {
        var (starts, writer) = (new CSharpWriter(layouts, this) { Prefix = "b" }, new CSharpWriter(layouts, this));
        var first = begin(starts);
        var state = kinds.Select((kind, i) => new Leaf($"s{i}", kind)).ToList();
        var next = step(writer, state).Select(writer.Keep).ToList();
        text.Append($"static void K{count++}({Columns} c, int from, int to, global::Canopy.Cpu.CpuRows o)\n{{\n    unchecked\n    {{\n");
        Name(text, writer.OwnReads.Concat(starts.OwnReads).Concat(writes).Append(link).Append(done));
        foreach (var line in starts.Body) text.Append("        ").Append(line).Append('\n');
        text.Append("        if (o.Direction != 0)\n        {\n            for (var (i, last) = o.Direction > 0 ? (from, to) : (to - 1, from - 1); i != last; i += o.Direction)\n            {\n");
        text.Append($"                var up = c{link}[i];\n");
        for (var i = 0; i < kinds.Count; i++)
            text.Append($"                var s{i} = up < 0 ? {first[i].Text} : {CSharpWriter.Unpacked($"c{known[i]}[up]", kinds[i])};\n");
        foreach (var line in writer.Body) text.Append("                ").Append(line).Append('\n');
        text.Append("            }\n\n            return;\n        }\n\n");
        text.Append($$"""
                    var path = new int[64];
                    for (var start = from; start < to; start++)
                    {
                        var above = start;
                        var length = 0;
                        while (above >= 0 && global::System.Threading.Volatile.Read(ref c{{done}}[above]) == 0)
                        {
                            if (length == path.Length)
                            {
                                if (length > c{{done}}.Length) { o.Count = 1; return; }
                                global::System.Array.Resize(ref path, 2 * length);
                            }

                            path[length++] = above;
                            above = c{{link}}[above];
                            if (length < o.Furthest) continue;

                            o.IsLeft = true;
                            return;
                        }

                        if (length == 0) continue;

            """.Replace("\r", ""));
        for (var i = 0; i < kinds.Count; i++)
            text.Append($"            var s{i} = above < 0 ? {first[i].Text} : {CSharpWriter.Unpacked($"c{known[i]}[above]", kinds[i])};\n");
        text.Append("            while (length > 0)\n            {\n                var i = path[--length];\n");
        foreach (var line in writer.Body) text.Append("                ").Append(line).Append('\n');
        for (var i = 0; i < kinds.Count; i++) text.Append($"                s{i} = {next[i].Text};\n");
        text.Append($"                global::System.Threading.Volatile.Write(ref c{done}[i], 1);\n            }}\n        }}\n    }}\n}}\n");
        return ([.. writer.Reads.Concat(starts.Reads).Distinct()], [.. writer.Counts.Concat(starts.Counts).Distinct()]);
    }

    /// <summary>
    /// Adds a kernel that solves rows from their children. It begins at rows without any and climbs, and whoever solves the last
    /// child of a row goes on with that row.
    /// </summary>
    /// <param name="fold">Combines what is known of the children before one with that one.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddAscend(
        int link, int waits, int start, int members, IReadOnlyList<int> known, IReadOnlyList<int> writes, IReadOnlyList<Primitive> kinds,
        Func<KernelWriter, IReadOnlyList<Leaf>> begin, Func<KernelWriter, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>> fold, Action<KernelWriter, IReadOnlyList<Leaf>> step)
    {
        CSharpWriter starts = new(layouts, this) { Prefix = "b" }, folding = new(layouts, this) { Prefix = "f" }, writer = new(layouts, this);
        var first = begin(starts);
        var state = kinds.Select((kind, i) => new Leaf($"s{i}", kind)).ToList();
        var combined = fold(folding, state, [.. kinds.Select((kind, i) => new Leaf($"a{i}", kind))]).Select(folding.Keep).ToList();
        step(writer, state);
        text.Append($"static void K{count++}({Columns} c, int from, int to, global::Canopy.Cpu.CpuRows o)\n{{\n    unchecked\n    {{\n");
        Name(text, starts.OwnReads.Concat(folding.OwnReads).Concat(writer.OwnReads).Concat(writes).Concat([link, waits, start, members]));
        foreach (var line in starts.Body) text.Append("        ").Append(line).Append('\n');
        text.Append($$"""
                    var solved = 0;
                    for (var first = from; first < to; first++)
                    {
                        if (c{{start}}[first] != c{{start}}[first + 1]) continue;
                        for (var i = first; i >= 0;)
                        {

            """.Replace("\r", ""));
        for (var i = 0; i < kinds.Count; i++) text.Append($"            var s{i} = {first[i].Text};\n");
        text.Append($"            for (var j = c{start}[i]; j < c{start}[i + 1]; j++)\n            {{\n                var child = c{members}[j];\n");
        for (var i = 0; i < kinds.Count; i++) text.Append($"                var a{i} = {CSharpWriter.Unpacked($"c{known[i]}[child]", kinds[i])};\n");
        foreach (var line in folding.Body) text.Append("                ").Append(line).Append('\n');
        for (var i = 0; i < kinds.Count; i++) text.Append($"                s{i} = {combined[i].Text};\n");
        text.Append("            }\n\n");

        // The names inside a block may be those outside it.
        text.Append("            {\n");
        foreach (var line in writer.Body) text.Append("                ").Append(line).Append('\n');
        text.Append($$"""
                        }

                        solved++;
                        i = c{{link}}[i];
                        if (i >= 0 && (o.IsShared ? global::System.Threading.Interlocked.Decrement(ref c{{waits}}[i]) : --c{{waits}}[i]) != 0) break;
                    }
                    }

                    o.Count = solved;
                }
            }

            """.Replace("\r", ""));
        CSharpWriter[] all = [starts, folding, writer];
        return ([.. all.SelectMany(w => w.Reads).Distinct()], [.. all.SelectMany(w => w.Counts).Distinct()]);
    }

    /// <summary>
    /// Adds a kernel that solves rows from their children, whose states may be combined in any order. If parents come before
    /// or after all their children, one core goes over the rows once. Otherwise it climbs from those without children.
    /// </summary>
    /// <param name="step">Stores what a row has, given the number of its children's state, and gives the number of its own.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddRise(
        int link, int words, IReadOnlyList<int> writes, int states, IReadOnlyList<int> combined, int start, Func<KernelWriter, Leaf, Leaf> step)
    {
        var writer = new CSharpWriter(layouts, this);
        var next = writer.Keep(step(writer, new("state", Primitive.I32)));
        const int Bits = 3;
        var table = Enumerable.Range(0, 1 << 2 * Bits).Select(i => (A: i >> Bits, B: i & (1 << Bits) - 1)).Select(p => p.A < states && p.B < states ? combined[p.A * states + p.B] : 0);
        text.Append($"static void K{count++}({Columns} c, int from, int to, global::Canopy.Cpu.CpuRows o)\n{{\n    unchecked\n    {{\n");
        Name(text, writer.OwnReads.Concat(writes).Concat([link, words]));
        text.Append($"        global::System.ReadOnlySpan<byte> combined = [{string.Join(", ", table)}];\n");
        void Step(string indent)
        {
            foreach (var line in writer.Body) text.Append(indent).Append(line).Append('\n');
        }

        text.Append($$"""
                    if (o.Direction != 0)
                    {
                        for (var (i, last) = o.Direction > 0 ? (from, to) : (to - 1, from - 1); i != last; i += o.Direction)
                        {
                            var state = c{{words}}[i];

            """.Replace("\r", ""));
        Step("                ");
        text.Append($$"""
                            var up = c{{link}}[i];
                            if (up >= 0) c{{words}}[up] = combined[c{{words}}[up] << {{Bits}} | {{next.Text}}];
                        }

                        return;
                    }

                    var rising = new global::Canopy.Cpu.Rising(c{{words}}, combined, o.IsShared);
                    var (first, solved) = (from, 0);
                    while (true)
                    {
                        var i = rising.Take();
                        if (i < 0)
                        {
                            while (first < to && c{{words}}[first] != {{start}}) first++;
                            if (first < to) i = first++;
                            else if (rising.Drain()) continue;
                            else break;
                        }

                        var state = c{{words}}[i] & {{(1 << Bits) - 1}};

            """.Replace("\r", ""));
        Step("            ");
        text.Append($$"""
                        solved++;
                        if (c{{link}}[i] >= 0) rising.Give(c{{link}}[i], {{next.Text}});
                    }

                    o.Count = solved;
                }
            }

            """.Replace("\r", ""));
        return (writer.Reads, writer.Counts);
    }

    /// <summary>Gives a kernel's columns their names.</summary>
    void Name(StringBuilder text, IEnumerable<int> columns)
    {
        foreach (var column in columns.Distinct())
        {
            text.Append($"        var c{column} = c.{Accessor(column)}({column});\n");
            if (Indexes.Contains(column)) text.Append($"        var x{column} = c.Index({column});\n");
        }
    }

    /// <summary>The columns of starts that numbers may find their place in without a hash.</summary>
    public HashSet<int> Indexes { get; } = [];

    string Accessor(int column) => storage[column] switch { 'w' => "Wide", 'b' or 's' => "Bytes", _ => "Narrow" };

    /// <summary>The same kernel for several rows at a time, or null if it has operations without a vector form.</summary>
    IReadOnlyList<string>? Vectors(Action<KernelWriter> body)
    {
        var writer = new VectorWriter(layouts, storage);
        try
        {
            body(writer);
        }
        catch (VectorWriter.NoVectorForm)
        {
            return null;
        }

        // Rows that are written from their own number need it as a vector.
        const string Numbers = "var rows = new global::System.Numerics.Vector<int>(i) + global::System.Numerics.Vector<int>.Indices;";
        return writer.Body.Any(l => l.Contains("rows")) ? [Numbers, .. writer.Body] : writer.Body;
    }

    const string Columns = "global::Canopy.Cpu.CpuColumns";

    /// <summary>A row function, written once for each choice of the facts its sets come from.</summary>
    CSharpFunction Function(Function function, IReadOnlyList<Value> arguments)
    {
        var result = layouts.Leaves(function.Result);
        var type = result.Count == 1 ? CSharpWriter.Type(result[0]) : $"({string.Join(", ", result.Select(CSharpWriter.Type))})";
        return Method(function, arguments, type, "", (writer, parameters) => writer.Write(function, parameters));
    }

    /// <summary>A row function that writes the bytes it describes.</summary>
    CSharpFunction Written(Description description, IReadOnlyList<Value> arguments) =>
        Method(description, arguments, "void", ", global::Canopy.Cpu.CpuBytes w0", (writer, parameters) => writer.Write(description, parameters));

    CSharpFunction Method(RowFunction function, IReadOnlyList<Value> arguments, string type, string also, Action<CSharpWriter, IReadOnlyList<Value>> write)
    {
        var key = (function.Name, string.Join(",", arguments.Select(a => a.Set)));
        if (functions.TryGetValue(key, out var known)) return known;
        var writer = new CSharpWriter(layouts, this);
        var parameters = arguments.Select((a, i) => new Value(
            function.Parameters[i].Type,
            [.. layouts.Leaves(function.Parameters[i].Type).Select((kind, j) => new Leaf($"p{i}_{j}", kind))], a.Set)).ToList();
        write(writer, parameters);
        var name = $"F{functions.Count}";
        functions.Add(key, known = new(name, writer.Reads));
        var list = string.Concat(parameters.SelectMany(p => p.Leaves).Select(l => $", {CSharpWriter.Type(l.Kind)} {l.Text}"));
        text.Append($"static {type} {name}({Columns} c{also}{list})\n{{\n    unchecked\n    {{\n");
        foreach (var line in writer.Body) text.Append("        ").Append(line).Append('\n');
        text.Append("    }\n}\n");
        return known;
    }

    sealed record CSharpFunction(string Name, IReadOnlyCollection<int> Reads);

    public sealed class CSharpWriter(Layouts layouts, CSharpKernels kernels) : KernelWriter(layouts)
    {
        const string Access = "global::Canopy.Cpu.CpuColumns";
        const string Bits = "global::System.BitConverter";
        const string Numerics = "global::System.Numerics.BitOperations";

        bool inFunction;

        public IReadOnlyList<string> Body => Lines;

        /// <summary>The columns this kernel reads itself.</summary>
        public SortedSet<int> OwnReads { get; } = [];

        /// <summary>What declares the arrays, before the loop over rows.</summary>
        public IReadOnlyList<string> Arrays => arrays;

        readonly List<string> arrays = [];

        /// <summary>What a core does after its last row.</summary>
        public List<string> Endings { get; } = [];

        /// <summary>Whether the kernel can leave a row from within a loop.</summary>
        public bool CanStop { get; private set; }

        protected override string LoopText => "while (true) {";

        public override string NewArray(int count)
        {
            var name = NewName();
            arrays.Add($"var {name} = new int[{count}];");
            return name;
        }

        // Reading what is there first keeps cores from taking a place from each other for nothing.

        public override void Mark(int column, Leaf row) => Line($"if (c{column}[{row.Text}] == 0) c{column}[{row.Text}] = 1;");

        public override void Raise(int column, Leaf row, Leaf word, bool isSmallest)
        {
            var given = Let(word.Text, Primitive.U32);
            Line($"if ({given} {(isSmallest ? "<" : ">")} (uint)c{column}[{row.Text}]) {Access}.{(isSmallest ? "Lower" : "Raise")}(ref c{column}[{row.Text}], {given}, o.IsShared);");
        }

        public override void Claim(int isThere, IReadOnlyList<int> columns, Leaf row, IReadOnlyList<Leaf> parts, bool isOnce, string problem)
        {
            if (isOnce)
            {
                StoreAt(columns, parts, row);
                if (isThere >= 0) Line($"c{isThere}[{row.Text}] = 1;");
                return;
            }

            var values = parts.Select((p, i) => Stored(p, StorageOf(columns[i]) == 'w')).ToList();
            if (isThere < 0)
            {
                Line($"if (!{Access}.Claim(ref c{columns[0]}[{row.Text}], {values[0]}, o.IsShared)) c.Problem = {problem};");
                return;
            }

            Line($"if ({Access}.Begin(ref c{isThere}[{row.Text}], o.IsShared)) {{ {string.Concat(columns.Select((c, i) => $"c{c}[{row.Text}] = {values[i]}; "))}global::System.Threading.Volatile.Write(ref c{isThere}[{row.Text}], 1); }}");
            if (columns.Count > 0) Line($"else if ({string.Join(" || ", columns.Select((c, i) => $"c{c}[{row.Text}] != ({values[i]})"))}) c.Problem = {problem};");
        }

        public override void AddTo(int column, Leaf row, Leaf amount)
        {
            var name = NewName();
            arrays.Add($"var {name} = new global::Canopy.Cpu.Sums(c{column}, o.IsShared);");
            Line($"{name}.Add({row.Text}, {amount.Text});");
            Endings.Add($"{name}.Finish();");
        }

        public override Leaf IsSampled(Leaf row) => new(Let($"{Access}.IsSampled({row.Text})", Primitive.Bool), Primitive.Bool);

        public override void StopRow()
        {
            CanStop = true;
            Line("goto Next;");
        }

        public override Leaf Await(int column, Leaf row)
        {
            Reads.Add(column);
            OwnReads.Add(column);
            return new(Let($"{Access}.Await(c{column}, {row.Text})", Primitive.I32), Primitive.I32);
        }

        public override Leaf TakeOne(int column, Leaf row)
        {
            Reads.Add(column);
            OwnReads.Add(column);
            return new(Let($"global::System.Threading.Interlocked.Decrement(ref c{column}[{row.Text}]) + 1", Primitive.I32), Primitive.I32);
        }

        protected override Leaf Row => new("i", Primitive.I32);

        public void Write(Function function, IReadOnlyList<Value> parameters)
        {
            inFunction = true;
            WriteFunction(function, parameters);
        }

        public void Write(Description description, IReadOnlyList<Value> parameters)
        {
            inFunction = true;
            for (var i = 0; i < parameters.Count; i++) Define(description.Parameters[i].Id, parameters[i]);
            Write(0, description.Pieces);
        }

        public static string Type(Primitive kind) => kind switch
        {
            Primitive.Bool => "bool",
            Primitive.I8 => "sbyte",
            Primitive.U8 => "byte",
            Primitive.I16 => "short",
            Primitive.U16 => "ushort",
            Primitive.I32 => "int",
            Primitive.U32 => "uint",
            Primitive.I64 => "long",
            Primitive.U64 => "ulong",
            Primitive.F32 => "float",
            _ => "double",
        };

        protected override string TypeName(Primitive kind) => Type(kind);

        protected override Leaf Literal(Primitive kind, string value) => new(kind switch
        {
            Primitive.Bool => value == "0" ? "false" : value,
            Primitive.F32 => value == "0" ? "0f" : $"{Bits}.UInt32BitsToSingle({value}u)",
            Primitive.F64 => value == "0" ? "0d" : $"{Bits}.UInt64BitsToDouble({value}ul)",
            Primitive.I32 => value == "-2147483648" ? "int.MinValue" : Signed(value),
            Primitive.U32 => value + "u",
            Primitive.I64 => value == "-9223372036854775808" ? "long.MinValue" : Signed(value + "L"),
            Primitive.U64 => value + "ul",
            _ => $"({Type(kind)}){Signed(value)}",
        }, kind);

        static string Signed(string value) => value.StartsWith("-", StringComparison.Ordinal) ? $"({value})" : value;

        protected override Leaf LoadColumn(int column, string row, Primitive kind, bool mayBeMissing)
        {
            var storage = StorageOf(column);
            string array;
            if (inFunction)
            {
                array = $"c.{(storage switch { 'w' => "Wide", 'b' or 's' => "Bytes", _ => "Narrow" })}({column})";
            }
            else
            {
                OwnReads.Add(column);
                array = $"c{column}";
            }

            var stored = mayBeMissing || inFunction ? $"{Access}.At({array}, {row})" : $"{array}[{row}]";
            return new(kind switch
            {
                Primitive.Bool => $"{stored} != 0",
                Primitive.F32 => $"{Bits}.Int32BitsToSingle({stored})",
                Primitive.F64 => $"{Bits}.Int64BitsToDouble({stored})",
                Primitive.I32 when storage == 'n' => stored,
                Primitive.I64 => stored,
                _ => $"({Type(kind)}){stored}",
            }, kind);
        }

        char StorageOf(int column) => kernels.storage[column];

        protected override Leaf LoadRowCount(int rows) => new($"c.Rows({rows})", Primitive.I32);

        protected override void StoreColumn(int column, string place, Leaf value)
        {
            Line($"c{column}[{place}] = {Stored(value, StorageOf(column) == 'w')};");
        }

        static string Stored(Leaf value, bool isWide) => value.Kind switch
        {
            Primitive.Bool => isWide ? $"{value.Text} ? 1L : 0L" : $"{value.Text} ? 1 : 0",
            Primitive.F32 => $"{Bits}.SingleToInt32Bits({value.Text})",
            Primitive.F64 => $"{Bits}.DoubleToInt64Bits({value.Text})",
            _ => $"({(isWide ? "long" : "int")}){value.Text}",
        };

        protected override Leaf Has(int grown, IReadOnlyList<Leaf> words) =>
            new($"c.Has({grown}, {string.Join(", ", words.Select(w => $"(int){w.Text}"))})", Primitive.Bool);

        protected override Leaf LoadBit(int column, Leaf row)
        {
            OwnReads.Add(column);
            return new($"{Access}.HasBit(c{column}, {row.Text})", Primitive.Bool);
        }

        /// <summary>Which number each fact has while it spreads, by its bits, or -1 if nothing waits for it.</summary>
        public IReadOnlyDictionary<int, (int Fact, Spreading Spreads)> Spreads { get; init; } = new Dictionary<int, (int, Spreading)>();

        public override void SetBit(Leaf condition, int column, Leaf row) =>
            Line($"if ({condition.Text}) o.Spread.Reach(c{column}, n{column}, {Spreads[column].Fact}, {row.Text});");

        public override Leaf Member => new("at", Primitive.I32);

        public override void SetWord(Leaf condition, int bits, Leaf row, Leaf word) =>
            Line($"if ({condition.Text}) o.Spread.{(Spreads[bits].Spreads.IsSmallest ? "Lower" : "Raise")}(c{bits}, n{bits}, {Spreads[bits].Fact}, {row.Text}, c{Spreads[bits].Spreads.Words}, {word.Text});");

        /// <summary>A leaf as the 64 bits that carry it from one block of rows to the next.</summary>
        public static string Packed(Leaf leaf) => leaf.Kind == Primitive.Bool ? $"{leaf.Text} ? 1L : 0L" : $"(long){leaf.Text}";

        public static string Unpacked(string text, Primitive kind) => kind == Primitive.Bool ? $"{text} != 0" : $"({Type(kind)}){text}";

        /// <summary>Adds a row to one result of the general form.</summary>
        public void Make(int result, IReadOnlyList<Leaf> values, IReadOnlyList<int> writes)
        {
            Line($"if (made{result} == r{result}.Size) {{ r{result}.Grow(); {string.Concat(writes.Select((w, i) => $"r{result}_{i} = r{result}.{kernels.Accessor(w)}({i}); "))}}}");
            for (var i = 0; i < writes.Count; i++) Line($"r{result}_{i}[made{result}] = {Stored(values[i], StorageOf(writes[i]) == 'w')};");
            Line($"made{result}++;");
        }

        /// <summary>Writes pieces of bytes to one result of the general form.</summary>
        public void Write(int result, IEnumerable<Piece> pieces)
        {
            foreach (var piece in pieces)
                switch (piece)
                {
                    case TextPiece text: Line($"w{result}.Constant({Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text.Text, true)}u8);"); break;
                    case CallPiece call:
                        var arguments = call.Arguments.Select(Evaluate).ToList();
                        var called = kernels.Written(Layouts.Description(call.Description), arguments);
                        Reads.UnionWith(called.Reads);
                        Line($"{called.Name}(c, w{result}{string.Concat(arguments.SelectMany(a => a.Leaves).Select(l => $", {l.Text}"))});");
                        break;
                    case FixedPiece number: Line($"w{result}.Fixed((ulong){Evaluate(number.Value).Only.Text}, {number.Size});"); break;
                    case LebPiece { Signed: true } leb: Line($"w{result}.Signed({Evaluate(leb.Value).Only.Text});"); break;
                    case LebPiece leb: Line($"w{result}.Unsigned({Evaluate(leb.Value).Only.Text});"); break;
                    case RangePiece range:
                        var (bytes, input) = (Evaluate(range.Bytes), Layouts.Tables[Reading.Model.Bytes.Name].Columns[0][0]);
                        Reads.Add(input);
                        OwnReads.Add(input);
                        Line($"w{result}.Range({(inFunction ? $"c.Bytes({input})" : $"c{input}")}, {bytes.Leaves[0].Text}, {bytes.Leaves[1].Text});");
                        break;
                    case ChoosePiece choose: When(Evaluate(choose.Condition).Only, () => Write(result, choose.IfTrue), () => Write(result, choose.IfFalse)); break;
                    default: throw new NotSupportedException(piece.GetType().Name);
                }
        }

        public void Make(IReadOnlyList<Leaf> values, IReadOnlyList<int> writes)
        {
            Line($"if (made == o.Size) {{ o.Grow(); made = o.Count; {string.Concat(writes.Select((w, i) => $"o{i} = o.{kernels.Accessor(w)}({i}); "))}}}");
            for (var i = 0; i < writes.Count; i++) Line($"o{i}[made] = {Stored(values[i], StorageOf(writes[i]) == 'w')};");
            Line("made++;");
        }

        public override Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets) => new(
            Let($"{Access}.Bucket({words.Aggregate("0u", (hash, word) => $"{Access}.Hash({hash}, (int){word.Text})")}, {buckets.Text})", Primitive.I32), Primitive.I32);

        public override Leaf BucketIn(int start, IReadOnlyList<Leaf> words, Leaf buckets) =>
            kernels.Indexes.Contains(start) ? new(Let($"x{start}.Place({string.Join(", ", words.Select(w => $"(int){w.Text}"))})", Primitive.I32), Primitive.I32) : Bucket(words, buckets);

        protected override string HeadOf(int heads, IReadOnlyList<Leaf> words)
        {
            OwnReads.Add(heads);
            return $"c{heads}[{Access}.Slot({words.Aggregate("0u", (hash, word) => $"{Access}.Hash({hash}, (int){word.Text})")}, c{heads}.Length)]";
        }

        protected override string NextOfSet(int next, string row, Leaf isUnknown, Leaf everything)
        {
            OwnReads.Add(next);
            var after = $"c{next}[{row}]";
            return isUnknown.Text == "false" ? after : $"{isUnknown.Text} ? {row} + 1 < {everything.Text} ? {row} + 1 : -1 : {after}";
        }

        protected override string NextOf(int next, string row)
        {
            OwnReads.Add(next);
            return $"c{next}[{row}]";
        }

        public override void CountRow(Leaf condition, int column, int part) => Line($"if ({condition.Text}) number++;");

        protected override Leaf Select(Leaf condition, Leaf ifTrue, Leaf ifFalse) =>
            new($"({condition.Text} ? {ifTrue.Text} : {ifFalse.Text})", ifTrue.Kind);

        protected override Leaf Unary(UnaryKind kind, Leaf value, Primitive result) => new(kind switch
        {
            UnaryKind.Not => $"!{value.Text}",
            UnaryKind.Negate when result == Primitive.U64 => $"0ul - {value.Text}",
            UnaryKind.Negate => $"({Type(result)})(-{value.Text})",
            UnaryKind.Complement => $"({Type(result)})(~{value.Text})",
            UnaryKind.PopCount => $"{Numerics}.PopCount({Unsigned(value)})",
            UnaryKind.LeadingZeros => $"{Numerics}.LeadingZeroCount({Unsigned(value)})",
            _ => $"{Numerics}.TrailingZeroCount({Unsigned(value)})",
        }, result);

        static string Unsigned(Leaf value) => $"({(Layouts.IsWide(value.Kind) ? "ulong" : "uint")}){value.Text}";

        protected override Leaf Binary(BinaryKind kind, Leaf left, Leaf right, Primitive result)
        {
            var (a, b) = (left.Text, right.Text);
            var isBool = left.Kind == Primitive.Bool;
            var text = kind switch
            {
                BinaryKind.Equal => $"{a} == {b}",
                BinaryKind.NotEqual => $"{a} != {b}",
                BinaryKind.Less => $"{a} < {b}",
                BinaryKind.LessOrEqual => $"{a} <= {b}",
                BinaryKind.Greater => $"{a} > {b}",
                BinaryKind.GreaterOrEqual => $"{a} >= {b}",
                BinaryKind.And => $"{a} & {b}",
                BinaryKind.Or => $"{a} | {b}",
                BinaryKind.Xor => $"{a} ^ {b}",
                BinaryKind.Add => $"{a} + {b}",
                BinaryKind.Subtract => $"{a} - {b}",
                BinaryKind.Multiply => $"{a} * {b}",
                BinaryKind.Divide => $"{a} / {b}",
                BinaryKind.Remainder => $"{a} % {b}",
                BinaryKind.ShiftLeft => $"{a} << (int){b}",
                BinaryKind.ShiftRight => $"{a} >> (int){b}",
                BinaryKind.ShiftRightUnsigned => $"{a} >>> (int){b}",
                BinaryKind.RotateLeft => $"{Numerics}.RotateLeft({a}, (int){b})",
                BinaryKind.RotateRight => $"{Numerics}.RotateRight({a}, (int){b})",
                BinaryKind.Min => $"global::System.Math.Min({a}, {b})",
                BinaryKind.Max => $"global::System.Math.Max({a}, {b})",
                BinaryKind.AddSaturating or BinaryKind.SubtractSaturating when result is Primitive.I8 or Primitive.U8 or Primitive.I16 or Primitive.U16 =>
                    $"({Type(result)})global::System.Math.Clamp({a} {(kind == BinaryKind.AddSaturating ? '+' : '-')} {b}, {Type(result)}.MinValue, {Type(result)}.MaxValue)",
                _ => $"global::Canopy.Arithmetic.{kind}({a}, {b})",
            };
            var isExact = isBool || result is Primitive.Bool or Primitive.I32 or Primitive.U32 or Primitive.I64 or Primitive.U64 or Primitive.F64;
            return new(isExact ? text : $"({Type(result)})({text})", result);
        }

        protected override Leaf Convert(Leaf value, Primitive to) => new(
            value.Kind == Primitive.Bool ? $"({Type(to)})({value.Text} ? 1 : 0)"
            : to == Primitive.Bool ? $"{value.Text} != 0"
            : $"({Type(to)}){value.Text}", to);

        protected override IReadOnlyList<Leaf> WordsOf(Leaf value)
        {
            var (text, kind) = (value.Text, value.Kind);
            if (kind is Primitive.F32) (text, kind) = ($"{Bits}.SingleToInt32Bits({text})", Primitive.I32);
            if (kind is Primitive.F64) (text, kind) = ($"{Bits}.DoubleToInt64Bits({text})", Primitive.I64);
            IReadOnlyList<string> words = kind switch
            {
                Primitive.Bool => [$"{text} ? 1u : 0u"],
                Primitive.U8 or Primitive.U16 or Primitive.U32 => [$"(uint){text}"],
                Primitive.U64 => [$"(uint)({text} >> 32)", $"(uint){text}"],
                Primitive.I64 => [$"(uint)({text} >> 32) ^ 0x80000000u", $"(uint)({text})"],
                _ => [$"(uint)({text}) ^ 0x80000000u"],
            };
            return [.. words.Select(w => new Leaf(Let(w, Primitive.U32), Primitive.U32))];
        }

        protected override IReadOnlyList<Leaf> Leb(Leaf value, bool isSigned)
        {
            var name = NewName();
            Line($"var {name} = global::Canopy.Cpu.Leb128.{(isSigned ? "Signed" : "Unsigned")}({value.Text});");
            return
            [
                new($"{name}.Length", Primitive.I32), new($"{name}.First", Primitive.I32), new($"{name}.Second", Primitive.I32),
                new($"{name}.Third", Primitive.I32),
            ];
        }

        protected override string Let(string value, Primitive kind)
        {
            var name = NewName();
            Line($"{Type(kind)} {name} = {value};");
            return name;
        }

        protected override string Variable(string? value, Primitive kind)
        {
            var name = NewName();
            Line(value is null ? $"{Type(kind)} {name};" : $"{Type(kind)} {name} = {value};");
            return name;
        }

        protected override void While(string condition) => Line($"while ({condition}) {{");

        protected override string For(string counter, int count) => $"for (var {counter} = 0; {counter} < {count}; {counter}++) {{";

        protected override Value Call(Function function, IReadOnlyList<Value> arguments)
        {
            var called = kernels.Function(function, arguments);
            foreach (var column in called.Reads) Reads.Add(column);
            var result = Layouts.Leaves(function.Result);
            var name = NewName();
            Line($"var {name} = {called.Name}(c{string.Concat(arguments.SelectMany(a => a.Leaves).Select(l => $", {l.Text}"))});");
            return new(function.Result, [.. result.Select((kind, i) => new Leaf(result.Count == 1 ? name : $"{name}.Item{i + 1}", kind))]);
        }

        protected override void ReturnLeaves(IReadOnlyList<Leaf> leaves) =>
            Line($"return {(leaves.Count == 1 ? leaves[0].Text : $"({string.Join(", ", leaves.Select(l => l.Text))})")};");
    }
}
