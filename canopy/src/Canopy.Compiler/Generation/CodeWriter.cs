using System.Text;

namespace Canopy.Compiler.Generation;

/// <summary>Writes indented C#.</summary>
/// <param name="depth">How deep it begins.</param>
sealed class CodeWriter(int depth)
{
    readonly StringBuilder text = new();
    int depth = depth;

    public void Line(string line = "")
    {
        if (line == "}" || line.StartsWith("}", StringComparison.Ordinal)) depth--;
        text.Append(' ', line.Length == 0 ? 0 : depth * 4).Append(line).Append('\n');
        if (line == "{") depth++;
    }

    /// <summary>Adds whole lines that are indented already.</summary>
    public void Lines(string lines) => text.Append(lines);

    public void Open(string header)
    {
        Line(header);
        Line("{");
    }

    public void Close(string end = "}") => Line(end);

    public override string ToString() => text.ToString();
}
