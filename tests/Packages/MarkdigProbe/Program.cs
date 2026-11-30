using System;
using System.IO;
using System.Linq;
using System.Text;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Renderers.Normalize;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

static class Program
{
    const string Doc = @"# Title with *emphasis* and `code`

A paragraph with **bold**, _italic_, ~~strike~~, a [link](http://example.com/a?b=1&c=2 ""the title"") and an ![image](pic.png).
Second line of the paragraph, with a <span>raw html</span> and an autolink <http://auto.link/x>.

> A quote
> with two lines
>
> - nested item one
> - nested item two

1. first
2. second
   * inner a
   * inner b
3. third

```csharp
var x = 1 < 2 && ""a"" != ""b"";
```

    indented code block

| Name | Qty | Price |
|:-----|----:|:-----:|
| apple | 3 | 1.50 |
| pear | 10 | 0.25 |

Term footnote[^1] and a task list:

- [x] done
- [ ] todo

[^1]: The footnote text.

---

Setext heading
==============

Final line with \*escaped\* stars & ampersands &amp; entities &copy; and unicode café ☃.
";

    static void Main()
    {
        var plain = new MarkdownPipelineBuilder().Build();
        var adv = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

        Console.WriteLine(Markdown.ToHtml(Doc, plain));
        Console.WriteLine("=====");
        Console.WriteLine(Markdown.ToHtml(Doc, adv));
        Console.WriteLine("=====");
        Console.WriteLine(Markdown.ToPlainText(Doc, adv));
        Console.WriteLine("=====");

        var ast = Markdown.Parse(Doc, adv);
        foreach (var b in ast.Descendants())
        {
            string extra = b switch
            {
                HeadingBlock h => " level=" + h.Level,
                ListBlock l => " ordered=" + l.IsOrdered + " items=" + l.Count,
                FencedCodeBlock f => " info=" + f.Info + " lines=" + f.Lines.Count,
                Table t => " rows=" + t.Count + " cols=" + t.ColumnDefinitions.Count,
                ParagraphBlock p => " inlines=" + (p.Inline == null ? 0 : p.Inline.Count()),
                _ => ""
            };
            Console.WriteLine(b.GetType().Name + " line=" + b.Line + " span=" + b.Span.Start + "-" + b.Span.End + extra);
        }
        var links = ast.Descendants<LinkInline>().Select(l => (l.IsImage ? "img:" : "a:") + l.Url + "|" + l.Title).ToArray();
        Console.WriteLine(string.Join("; ", links));
        var emph = ast.Descendants<EmphasisInline>().Select(e => e.DelimiterChar + "" + e.DelimiterCount).ToArray();
        Console.WriteLine(string.Join(",", emph));

        var sw = new StringWriter();
        var norm = new NormalizeRenderer(sw);
        adv.Setup(norm);
        norm.Render(ast);
        Console.WriteLine(sw.ToString().Replace("\r\n", "\n"));

        var sb = new StringBuilder();
        for (int i = 0; i < 200; i++) sb.Append("line ").Append(i).Append(" with *em* and [l](u").Append(i).Append(")\n\n");
        string big = Markdown.ToHtml(sb.ToString(), adv);
        Console.WriteLine(big.Length + " " + big.GetHashCode().GetType().Name + " " + big.Substring(0, 60).Replace("\n", "|") + " " + big.Substring(big.Length - 40).Replace("\n", "|"));

        foreach (var src in new[] { "", " ", "*", "**a", "[a](", "<div>\n*x*\n</div>", "- a\n\n  b\n- c", "1) x\n2) y", "# \n#\n", "a  \nb\\\nc", "`` a`b ``", "<!-- c -->\ntext" })
            Console.WriteLine("[" + src.Replace("\n", "\\n") + "] -> " + Markdown.ToHtml(src, adv).Replace("\n", "|"));
    }
}
