using System.Text;

namespace Canopy.Compiler.Rules;

/// <summary>What fillers of each role have, by the names that frames have for it.</summary>
static class Roles
{
    /// <summary>
    /// What A to F are for each role, then what its texts are, and then what may be so of it. A number may be a column that gets a name, or whose
    /// size gets one too ("sized"), or that of a row count ("rows"). The index of a filler has the name of its role.
    /// </summary>
    static (string Numbers, string Texts, string Traits) Of(Role role) => role switch
    {
        Role.Apply => ("rows rows", "", "stops, prepares"),
        Role.Stream or Role.Along => ("", "", "prepares"),
        Role.Parts => ("column numbers", "", "counts"),
        Role.Climb => ("column link, column done", "", ""),
        Role.Ascend => ("column link, column waits, column start, column members", "", ""),
        Role.Rise => ("column link, column words, number begin", "combined, next", ""),
        Role.Function => ("", "", "writes, several"),
        Role.Sizes or Role.Emplace or Role.Compact => ("rows rows", "", ""),
        Role.Stage => ("rows rows, column made", "", "counts"),
        Role.Chain => ("column next, sized heads", "hash", ""),
        Role.Links => ("", "from, to, first, least, most", ""),
        Role.Count => ("rows all, column numbers, number tables", "", ""),
        Role.Begin => ("rows all, column changed", "", ""),
        Role.Push => ("column changed", "", ""),
        Role.Spread => ("number facts, number passing", "", ""),
        Role.Folding or Role.Carrying or Role.Finishing => ("rows rows, number states, number threads, number words, number group", "first, moved, made", ""),
        Role.Advance => ("number stage, number record, number uses, number sources", "", "begins, goes, gives"),
        Role.Adding or Role.Claiming or Role.Placing => ("number record, number facts", "first, count, others", ""),
        Role.Flow => ("column control, number facts, number sources, number uses, number begun, number rules", "room, size, numbers, usual", "counts, awaits, improves"),
        Role.Part => ("rows rows", "", ""),
        Role.Fact => ("column known, column words, rows rows, column next, column other", "", "awaited, valued, least"),
        Role.Use => ("column start, column members, number target, number to", "", "own, marks, itself"),
        Role.Result => ("", "", "writes, stacked"),
        Role.Write => ("number column", "", ""),
        Role.State => ("column known", "first, next", ""),
        Role.Given or Role.Parameter or Role.Found or Role.Passed => ("", "text", ""),
        Role.Set => ("number grown, sized slots_of", "", ""),
        Role.Held => ("column column, number register", "", ""),
        Role.Cleared or Role.Kept or Role.Live => ("column column", "", ""),
        Role.Case => ("", "at, which", "many"),
        Role.Total => ("number offset", "moved, made", ""),
        Role.Library => ("", "text, shared", ""),
        Role.Counted => ("number script, number by", "", ""),
        Role.Bounded => ("sized column", "", ""),
        Role.Grown => ("sized slots_of, column index, sized ready, column first, column count_of, column follower", "one, two, depth, deepest", "keyed, hashed, placed, paired, listed, nested, awaited"),
        Role.Index => ("column next, sized heads", "hash", ""),
        Role.Word or Role.Other => ("column column, number register", "", ""),
        Role.Source => ("number first_use, rows rows", "", "stated"),
        Role.Task => ("number label, number next, column after", "", "begins, lists, goes, shared, follows, leads"),
        Role.Array => ("", "name", ""),
        Role.Renamed => ("number name, number like", "", ""),
        Role.Branch => ("number label, number next, column after, number below", "", "shared, follows, leads, opens, turns, closes, alone"),
        Role.Better => ("column value, number given, column pending, sized list", "type", "awaited, least"),
        Role.Wait => ("column ready, number below, column pending, column list", "", "opens, turns, closes, alone, listed"),
        Role.Told => ("number name, column column, sized length", "", "checked"),
        _ => ("", "", ""),
    };

    /// <summary>Whether a role has those of another, or else they are the kernel's.</summary>
    public static bool Has(Role outer, Role inner) => inner is Role.Name or Role.Size || (outer, inner) is (Role.Fact, Role.Use) or (Role.Result, Role.Write) or (Role.Start, Role.Given)
        or (Role.Function, Role.Result or Role.Parameter or Role.Body) or (Role.Set, Role.Held) or (Role.Grown, Role.Word or Role.Other or Role.Held or Role.Index or Role.Found or Role.Better) or (Role.Task, Role.Found or Role.Passed) or (Role.Branch, Role.Told);

    static string[] Split(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static readonly IReadOnlyList<IReadOnlyDictionary<string, (Filling Filling, int Field)>> fields = [.. Enum.GetValues<Role>().Select(Read)];

    /// <summary>What a name stands for: how it is written, and which field it is.</summary>
    public static IReadOnlyDictionary<string, (Filling Filling, int Field)> FieldsOf(Role role) => fields[(int)role];

    static IReadOnlyDictionary<string, (Filling, int)> Read(Role role)
    {
        var (numbers, texts, _) = Of(role);
        var result = new Dictionary<string, (Filling, int)>();
        if (role != Role.None) result.Add(role.ToString().ToLowerInvariant(), (Filling.Number, Index));
        foreach (var (number, field) in Split(numbers).Index())
            result[field.Split(' ')[1]] = (field.Split(' ')[0] switch { "number" => Filling.Number, "rows" => Filling.Rows, _ => Filling.Column }, number);
        foreach (var (number, field) in Split(texts).Index()) result[field] = (Filling.Text, number);
        return result;
    }

    /// <summary>The field that says which of its role a filler is.</summary>
    public const int Index = 6;

    static readonly IReadOnlyList<int> columns = [.. Enum.GetValues<Role>().Select(role => Split(Of(role).Numbers).Select((f, i) => f.Split(' ')[0] switch { "column" => 1 << i, "sized" => 1 << i | 1 << (i + Index), _ => 0 }).Sum())];

    /// <summary>A bit for each of A to F that is a column, and further on one for those whose size has a name.</summary>
    public static int ColumnsOf(Role role) => columns[(int)role];

    /// <summary>Whether fillers of a role have a kind.</summary>
    public static bool HasKind(Role role) => role is Role.State or Role.Given or Role.Parameter or Role.Result or Role.Cleared or Role.Kept or Role.Total or Role.Register or Role.Held;

    /// <summary>Whether something of a role can have a trait. What is so of its kind, and whether it is the first, can be so of all that kernels have, and any kernel can be atomic.</summary>
    public static bool MayBe(Role role, string trait) => trait == "first" ? role >= Role.Body : trait == "atomic" ? role is > Role.None and < Role.Body : trait is "truth" or "wide" ? HasKind(role) : Split(Of(role).Traits).Contains(trait);
}

/// <summary>A place of a frame, before it is in a table.</summary>
sealed record ReadSpot(string Text, Filling Filling, int Depth, Role Outer, Role Inner, bool IsOfKernel, int Section, int Step, int Level, int Field, long Mask, long Value);

/// <summary>
/// Reads frames. A place is a word between two paragraph signs:
/// <list type="bullet">
/// <item><c>for role</c> repeats what follows it for each filler with that role, and <c>if trait</c> has it there only if that holds, up to <c>end</c>.
/// <c>unless</c> and <c>else</c> say the opposite.</item>
/// <item><c>lines</c> is what the body that is repeated does, and <c>lines role</c> what the only one with that role does. <c>before</c> and <c>after</c> are what it has around all rows.</item>
/// <item><c>names</c> and <c>sizes</c> give columns their names, and <c>find names</c> and <c>find sizes</c> find what they stand for.</item>
/// <item>Any other is a value of what is repeated, or else of the kernel, as <see cref="Roles"/> names them. After <c>#</c> it is the number itself, and after <c>stored</c>, <c>size</c> or <c>pointer</c> how that column is stored, how many values it has, and the type of what points to it.
/// The name of a role is the number of the one that is repeated.</item>
/// </list>
/// A line that has nothing but words that write nothing is not there, and neither is anything else of a line of lines.
/// </summary>
sealed class FrameReader
{
    const char Sign = '§';

    readonly Role kernel;
    readonly List<ReadSpot> spots = [];
    readonly StringBuilder text = new();

    /// <summary>What is repeated here, and which traits have to hold. A block that repeats something has a role.</summary>
    readonly Stack<(Role Role, int Shift, long Mask, long Value)> blocks = new();
    readonly List<Role> repeated = [];
    long mask, value;
    int section, step, last;

    FrameReader(Role kernel) => this.kernel = kernel;

    /// <param name="depth">How deep all of it is in blocks.</param>
    public static IReadOnlyList<ReadSpot> Read(Role kernel, string frame, int depth)
    {
        var reader = new FrameReader(kernel);
        foreach (var line in frame.Replace("\r", "").TrimEnd('\n').Split('\n'))
        {
            var parts = line.Split(Sign);
            var isPlain = parts.Where((_, i) => i % 2 == 0).Any(p => p.Trim(' ').Length > 0);
            var words = parts.Where((_, i) => i % 2 == 1).ToList();
            if (!isPlain && words.Count > 0 && words.All(w => IsSilent(w) || IsLines(w)))
            {
                foreach (var word in words) reader.Take(word, depth + line.TakeWhile(c => c == ' ').Count() / 4);
                continue;
            }

            if (line.Length > 0) reader.text.Append(' ', 4 * depth);
            for (var i = 0; i < parts.Length; i++)
                if (i % 2 == 0) reader.text.Append(parts[i]);
                else reader.Take(parts[i], 0);
            reader.text.Append('\n');
        }

        reader.Flush();
        if (reader.blocks.Count > 0) throw new FormatException($"The frame of {kernel} has a block without an end.");
        return reader.spots;
    }

    static bool IsSilent(string word) => word.Split(' ')[0] is "for" or "if" or "unless" or "else" or "end";

    static bool IsLines(string word) => word is "lines" or "names" or "sizes" || (word.Contains(' ') && word.Split(' ')[0] is ("lines" or "before" or "after" or "find"));

    void Flush()
    {
        if (text.Length > 0) Add(Filling.Nothing, 0, 0);
    }

    void Add(Filling form, int level, int field, int depth = 0)
    {
        if (repeated.Count == 0) section = ++last;
        if (repeated.Count == 1) step = ++last;
        var outer = repeated.Count > 0 ? repeated[0] : Role.None;
        var inner = repeated.Count > 1 ? repeated[1] : Role.None;
        spots.Add(new(text.ToString(), form, depth, outer, inner, inner != Role.None && !Roles.Has(outer, inner), section, repeated.Count == 0 ? 0 : step, level, field, mask, value));
        text.Clear();
    }

    void Open(string role)
    {
        if (repeated.Count == 2) throw new FormatException($"The frame of {kernel} repeats {role} too deep.");
        if (repeated.Count == 0) section = ++last;
        if (repeated.Count == 1) step = ++last;
        repeated.Add(Enum.Parse<Role>(role, ignoreCase: true));
    }

    void Take(string word, int depth)
    {
        var parts = word.Split(' ');
        switch (parts[0])
        {
            case "for":
                Flush();
                blocks.Push((Enum.Parse<Role>(parts[1], ignoreCase: true), 0, mask, value));
                Open(parts[1]);
                break;
            case "if" or "unless":
                Flush();
                var shift = ShiftOf(parts[1]);
                blocks.Push((Role.None, shift, mask, value));
                mask |= 1L << shift;
                if (parts[0] == "if") value |= 1L << shift;
                break;
            case "else":
                Flush();
                value ^= 1L << blocks.Peek().Shift;
                break;
            case "end":
                Flush();
                var ended = blocks.Pop();
                (mask, value) = (ended.Mask, ended.Value);
                if (ended.Role != Role.None) repeated.RemoveAt(repeated.Count - 1);
                break;
            case "names" or "sizes" or "find":
                Flush();
                Open(parts[^1].TrimEnd('s'));
                Add(parts[0] == "find" ? Filling.Find : Filling.Declare, repeated.Count, Roles.Index, depth);
                repeated.RemoveAt(repeated.Count - 1);
                break;
            case "lines" or "before" or "after" when word != "after":
                Flush();
                if (parts.Length > 1) Open(parts[1]);
                Add(Enum.Parse<Filling>(parts[0], ignoreCase: true), repeated.Count, 0, depth);
                if (parts.Length > 1) repeated.RemoveAt(repeated.Count - 1);
                break;
            case "number" when !Roles.FieldsOf(kernel).ContainsKey("number"): Add(Filling.Kernel, 0, Roles.Index); break;
            case "kind": Add(Filling.Kind, Enumerable.Range(1, repeated.Count).Last(level => Roles.HasKind(RoleAt(level))), 0); break;
            case "slots": Add(Filling.Slots, 0, Roles.Index); break;
            case "stored" or "size" or "pointer" or "place" when parts.Length > 1: Place(parts[1], Enum.Parse<Filling>(parts[0], ignoreCase: true)); break;
            default: Place(word.TrimStart('#'), word[0] == '#' ? Filling.Number : null); break;
        }
    }

    Role RoleAt(int level) => level == 0 ? kernel : repeated[level - 1];

    void Place(string name, Filling? form)
    {
        for (var level = repeated.Count; level >= 0; level--)
            if (Roles.FieldsOf(RoleAt(level)).TryGetValue(name, out var found))
            {
                Add(form ?? found.Filling, level, found.Field);
                return;
            }

        throw new FormatException($"Nothing in the frame of {kernel} is called {name}.");
    }

    /// <summary>Where a trait is among those of all levels. It is that of the innermost level that may have it.</summary>
    int ShiftOf(string trait)
    {
        for (var level = repeated.Count; level >= 0; level--)
            if (Roles.MayBe(RoleAt(level), trait)) return 20 * level + System.Numerics.BitOperations.TrailingZeroCount((int)Enum.Parse<Traits>(trait, ignoreCase: true));
        throw new FormatException($"Nothing in the frame of {kernel} can be {trait}.");
    }
}
