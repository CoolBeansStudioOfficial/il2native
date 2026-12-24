using System.Text;

namespace Canopy.Compiler.Rules;

/// <summary>What the values of fillers are, by the names that frames have for them.</summary>
static class Roles
{
    /// <summary>What A to D are for each role, and then what its texts are. The index of a filler has the name of its role.</summary>
    static string FieldsOf(Role role) => role switch
    {
        Role.Parts => "column numbers",
        Role.Climb => "column link, column done",
        Role.Ascend => "column link, column waits, column start, column members",
        Role.Rise => "column link, column words, number begin; combined, next",
        Role.Part => "rows rows",
        Role.Fact => "column known, column words, rows rows",
        Role.Use => "column start, column members, number target, number to",
        Role.Write => "number column",
        Role.State => "column known; first, next",
        Role.Given or Role.Parameter => "; text",
        _ => "",
    };

    /// <summary>Whose those are that a role has, if not the kernel's.</summary>
    public static bool Has(Role outer, Role inner) => inner == Role.Name || (outer, inner) is (Role.Fact, Role.Use) or (Role.Result, Role.Write) or (Role.Start, Role.Given);

    /// <summary>Whether something of a role can have a trait.</summary>
    public static bool MayBe(Role role, Traits trait) => trait switch
    {
        Traits.First => role is not (Role.Apply or Role.Parts or Role.Push or Role.Stream or Role.Along or Role.Climb or Role.Ascend or Role.Rise or Role.Function),
        Traits.Truth => role is Role.State or Role.Parameter or Role.Given or Role.Result,
        Traits.Counts => role == Role.Parts,
        Traits.Stops => role == Role.Apply,
        Traits.Prepares => role is Role.Apply or Role.Stream or Role.Along,
        Traits.Awaited => role == Role.Fact,
        Traits.Own or Traits.Marks or Traits.Itself => role == Role.Use,
        Traits.Stacked => role == Role.Result,
        Traits.Writes => role is Role.Result or Role.Function,
        Traits.Several => role == Role.Function,
        _ => false,
    };

    static readonly IReadOnlyList<IReadOnlyDictionary<string, (Filling Filling, int Field)>> fields = [.. Enum.GetValues<Role>().Select(Read)];

    /// <summary>What a name stands for: how it is written, and which field it is.</summary>
    public static IReadOnlyDictionary<string, (Filling Filling, int Field)> Of(Role role) => fields[(int)role];

    static IReadOnlyDictionary<string, (Filling, int)> Read(Role role)
    {
        var result = new Dictionary<string, (Filling, int)>();
        if (role == Role.None) return result;
        result.Add(role.ToString().ToLowerInvariant(), (Filling.Number, Index));
        var parts = FieldsOf(role).Split(';');
        foreach (var (number, field) in parts[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Index())
            result.Add(field.Split(' ')[1], (Enum.Parse<Filling>(field.Split(' ')[0], ignoreCase: true), number));
        if (parts.Length > 1)
            foreach (var (number, field) in parts[1].Split(',', StringSplitOptions.TrimEntries).Index()) result.Add(field, (Filling.Text, number));
        return result;
    }

    /// <summary>The field that says which of its role a filler is.</summary>
    public const int Index = 4;

    static readonly IReadOnlyList<int> columns = [.. Enum.GetValues<Role>().Select(role => Of(role).Values.Where(f => f.Filling == Filling.Column).Sum(f => 1 << f.Field))];

    /// <summary>A bit for each of A to D that is a column.</summary>
    public static int ColumnsOf(Role role) => columns[(int)role];
}

/// <summary>A place of a frame, before it is in a table.</summary>
sealed record ReadSpot(string Text, Filling Filling, int Depth, Role Outer, Role Inner, bool IsOfKernel, int Section, int Step, int Level, int Field, long Mask, long Value);

/// <summary>
/// Reads frames. A place is a word between two paragraph signs:
/// <list type="bullet">
/// <item><c>for role</c> repeats what follows it for each filler with that role, and <c>if trait</c> has it there only if that holds, up to <c>end</c>.
/// <c>unless</c> and <c>else</c> say the opposite.</item>
/// <item><c>lines</c> is what the body that is repeated does, and <c>lines role</c> what the only one with that role does. <c>before</c> and <c>after</c> are what it has around all rows.</item>
/// <item><c>names</c> gives columns their names.</item>
/// <item>Any other is a value of what is repeated, or else of the kernel, as <see cref="Roles"/> names them. After <c>#</c> it is the number itself, and after <c>stored</c> how that column is stored.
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

    static bool IsLines(string word) => word.Split(' ')[0] is "lines" or "before" or "after" or "names";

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
                var shift = ShiftOf(Enum.Parse<Traits>(parts[1], ignoreCase: true));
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
            case "names":
                Flush();
                Open("name");
                Add(Filling.Declare, repeated.Count, Roles.Index, depth);
                repeated.RemoveAt(repeated.Count - 1);
                break;
            case "lines" or "before" or "after":
                Flush();
                if (parts.Length > 1) Open(parts[1]);
                Add(Enum.Parse<Filling>(parts[0], ignoreCase: true), repeated.Count, 0, depth);
                if (parts.Length > 1) repeated.RemoveAt(repeated.Count - 1);
                break;
            case "number": Add(Filling.Kernel, 0, Roles.Index); break;
            case "kind": Add(Filling.Kind, repeated.Count, 0); break;
            case "stored": Place(parts[1], Filling.Stored); break;
            default: Place(word.TrimStart('#'), word[0] == '#' ? Filling.Number : null); break;
        }
    }

    Role RoleAt(int level) => level == 0 ? kernel : repeated[level - 1];

    void Place(string name, Filling? form)
    {
        for (var level = repeated.Count; level >= 0; level--)
            if (Roles.Of(RoleAt(level)).TryGetValue(name, out var found))
            {
                Add(form ?? found.Filling, level, found.Field);
                return;
            }

        throw new FormatException($"Nothing in the frame of {kernel} is called {name}.");
    }

    /// <summary>Where a trait is among those of all levels. It is that of the innermost level that may have it.</summary>
    int ShiftOf(Traits trait)
    {
        for (var level = repeated.Count; level >= 0; level--)
            if (Roles.MayBe(RoleAt(level), trait)) return 20 * level + System.Numerics.BitOperations.TrailingZeroCount((int)trait);
        throw new FormatException($"Nothing in the frame of {kernel} can be {trait}.");
    }
}
