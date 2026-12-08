using Markdig;
using Markdig.Syntax;
using Markdown.ColorCode;

// A small program over packages: Markdig renders Markdown, ColorCode highlights its code blocks.
var pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().UseColorCode().Build();
var page = """
    # Proof 4

    Built **without** a .NET install:

    - restored from *nuget.org*
    - compiled by Roslyn as WebAssembly
    - compiled by il2native as WebAssembly

    | step | tool |
    |------|------|
    | C#   | `csc.wasm` |
    | IL   | `il2native.wasm` |

    ```csharp
    record Point(int X, int Y);
    var p = new Point(3, 4); // a record
    ```
    """;
Console.Write(Markdig.Markdown.ToHtml(page, pipeline));

var document = Markdig.Markdown.Parse(page, pipeline);
var headings = document.Descendants<HeadingBlock>().Select(h => h.Inline?.FirstChild?.ToString()).ToList();
Console.WriteLine($"headings: {string.Join(", ", headings)}");
Console.WriteLine(Words.Top("the quick brown fox jumps over the lazy dog the end", 3));

static class Words
{
    public static string Top(string text, int n)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var w in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            counts[w] = counts.TryGetValue(w, out var c) ? c + 1 : 1;
        return string.Join(", ", counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(n).Select(p => $"{p.Key}={p.Value}"));
    }
}
