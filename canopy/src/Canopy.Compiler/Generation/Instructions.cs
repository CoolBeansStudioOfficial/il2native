using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Generation;

/// <summary>Puts the lines of kernels into the tables that Canopy's own rules read.</summary>
sealed class Instructions(TableBuilder<byte> bytes, TableBuilder<Instruction> instructions, TableBuilder<Operand> operands)
{
    readonly Dictionary<string, Range<byte>> known = [];

    public Range<Instruction> Add(IReadOnlyList<CodeLine> lines) => instructions.AddRange([.. lines.Select(line => new Instruction(
        line.Do, line.Kind, line.From, line.Depth, Bytes(line.Result), line.Operands.Count == 0 ? Range<Operand>.Empty : operands.AddRange([.. line.Operands.Select(o => new Operand(Bytes(o.Text), o.Kind))]), line.A, line.B))]);

    public Range<byte> Bytes(string text) => text.Length == 0 ? Range<byte>.Empty : known.TryGetValue(text, out var before) ? before : known[text] = bytes.AddRange(Encoding.UTF8.GetBytes(text));
}
