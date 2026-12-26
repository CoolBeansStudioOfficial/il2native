using System.Text;

namespace Canopy.WebGpu;

/// <summary>
/// Kernels for a heap that is larger than what a kernel can see through one binding. It is seen through several then, each a
/// window on one part of it. That costs a choice for each access, so only runs that need so much memory have it.
/// </summary>
static class Windows
{
    /// <summary>The most windows. A kernel has other bindings too, and every device allows eight.</summary>
    public const int Most = 5;

    /// <summary>Where the windows after the first are bound.</summary>
    public const int FirstBinding = 3;

    static readonly string[] Changes = ["Add", "Sub", "Max", "Min", "Or", "And", "Exchange"];

    /// <summary>The same kernel for a heap in so many windows, each with a power of two of words.</summary>
    public static string In(string text, int windows, int bits)
    {
        // What stands in for a kernel that the card cannot take sees no heap.
        if (windows == 1 || text == GpuCommands.Unused) return text;
        var isShared = text.Contains("heap: array<atomic<u32>>", StringComparison.Ordinal);
        var isFours = text.Contains("heap: array<vec4<u32>>", StringComparison.Ordinal);
        var element = isShared ? "atomic<u32>" : isFours ? "vec4<u32>" : "u32";

        // A window has as many words whatever its entries are.
        if (isFours) bits -= 2;
        var declaration = $"@group(0) @binding(0) var<storage, read_write> heap: array<{element}>;";
        var body = text.Remove(text.IndexOf(declaration, StringComparison.Ordinal), declaration.Length).TrimStart();
        var all = new StringBuilder();

        // What a kernel asks for comes before anything else in it.
        if (body.StartsWith(GpuCommands.Subgroups, StringComparison.Ordinal))
        {
            all.Append(GpuCommands.Subgroups);
            body = body[GpuCommands.Subgroups.Length..];
        }

        for (var i = 0; i < windows; i++) all.Append($"@group(0) @binding({(i == 0 ? 0 : FirstBinding + i - 1)}) var<storage, read_write> heap{i}: array<{element}>;\n");
        var used = Rewritten(body);
        var entry = isFours ? "vec4<u32>" : "u32";
        Function("load", "", entry, place => isShared ? $"return atomicLoad(&{place});" : $"return {place};");
        Function("store", $", value: {entry}", "", place => isShared ? $"atomicStore(&{place}, value);" : $"{place} = value;");
        if (isFours) Function("part", ", which: u32, value: u32", "", place => $"{place}[which] = value;");
        if (isShared)
        {
            foreach (var change in Changes) Function(change, ", value: u32", "u32", place => $"return atomic{change}(&{place}, value);");
            all.Append("struct HeapSwap { old_value: u32, exchanged: bool }\n");
            Function(
                "CompareExchangeWeak", ", held: u32, value: u32", "HeapSwap",
                place => $"let swap = atomicCompareExchangeWeak(&{place}, held, value); return HeapSwap(swap.old_value, swap.exchanged);");
        }

        return all.Append(used).ToString();

        void Function(string name, string more, string result, Func<string, string> body)
        {
            if (!used.Contains($"heap_{name}(", StringComparison.Ordinal)) return;
            all.Append($"fn heap_{name}(place: u32{more}){(result == "" ? "" : $" -> {result}")} {{\n    let inside = place & {(1u << bits) - 1}u;\n    switch place >> {bits}u {{\n");
            for (var i = 0; i < windows; i++)
                all.Append($"        {(i == windows - 1 ? "default" : $"case {i}u")}: {{ {body($"heap{i}[inside]")} }}\n");
            all.Append("    }\n}\n");
        }
    }

    /// <summary>Calls functions wherever a kernel uses the heap.</summary>
    static string Rewritten(string text)
    {
        const string Use = "heap[", Atomic = "atomic";
        var result = new StringBuilder();
        var at = 0;
        while (text.IndexOf(Use, at, StringComparison.Ordinal) is >= 0 and var next)
        {
            var (end, depth) = (next + Use.Length, 1);
            for (; depth > 0; end++) depth += text[end] switch { '[' => 1, ']' => -1, _ => 0 };
            var place = Rewritten(text[(next + Use.Length)..(end - 1)]);
            if (next > 0 && text[next - 1] == '&')
            {
                // An atomic operation, whose name and bracket come before.
                var name = text.LastIndexOf(Atomic, next, StringComparison.Ordinal);
                var operation = text[(name + Atomic.Length)..(next - 2)];
                result.Append(text, at, name - at).Append($"heap_{(operation is "Load" or "Store" ? operation.ToLowerInvariant() : operation)}({place}");
                at = end;
                continue;
            }

            result.Append(text, at, next - at);

            // A store into one word of an entry of four.
            if (At(end) == '[')
            {
                var (after, open) = (end + 1, 1);
                for (; open > 0; after++) open += text[after] switch { '[' => 1, ']' => -1, _ => 0 };
                var assigned = after;
                while (At(assigned) == ' ') assigned++;
                if (At(assigned) == '=' && At(assigned + 1) != '=')
                {
                    var last = text.IndexOf(';', assigned);
                    result.Append($"heap_part({place}, {text[(end + 1)..(after - 1)]}, {Rewritten(text[(assigned + 1)..last].Trim())})");
                    at = last;
                    continue;
                }
            }

            var stop = end;
            while (At(stop) == ' ') stop++;
            var equals = At(stop) is '=' ? stop : At(stop + 1) is '=' && At(stop) is '+' or '-' or '|' or '&' or '^' ? stop + 1 : -1;
            if (equals >= 0 && At(equals + 1) != '=')
            {
                var last = text.IndexOf(';', equals);
                var value = Rewritten(text[(equals + 1)..last].Trim());
                result.Append(equals == stop ? $"heap_store({place}, {value})" : $"heap_store({place}, heap_load({place}) {text[stop]} ({value}))");
                at = last;
                continue;
            }

            result.Append($"heap_load({place})");
            at = end;
        }

        return result.Append(text, at, text.Length - at).ToString();

        char At(int place) => place < text.Length ? text[place] : ';';
    }
}
