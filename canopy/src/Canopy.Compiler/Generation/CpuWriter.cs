using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Generation;

/// <summary>Has Canopy's own rules write the kernels of the CPU back end.</summary>
static class CpuWriter
{
    /// <param name="depth">How deep the methods are.</param>
    public static string Write(IReadOnlyList<CodeLine> lines, int depth)
    {
        var input = new CpuWriting.Input();
        var known = new Dictionary<string, Range<byte>>();
        foreach (var line in lines)
            input.Instruction.Add(new(
                line.Do, line.Kind, line.From, line.Depth == 0 ? depth : depth + 1 + line.Depth, Bytes(line.Result),
                line.Operands.Count == 0 ? Range<Operand>.Empty : input.Operand.AddRange([.. line.Operands.Select(o => new Operand(Bytes(o)))]), line.A, line.B));
        var result = CpuWriting.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        return Encoding.UTF8.GetString(output.Kernels.Span);

        Range<byte> Bytes(string text) => text.Length == 0 ? Range<byte>.Empty : known.TryGetValue(text, out var before) ? before : known[text] = input.Bytes.AddRange(Encoding.UTF8.GetBytes(text));
    }
}
