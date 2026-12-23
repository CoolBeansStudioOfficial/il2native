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
        new Instructions(input.Bytes, input.Instruction, input.Operand).Add([.. lines.Select(l => l with { Depth = l.Depth == 0 ? depth : depth + 1 + l.Depth })]);
        var result = CpuWriting.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        return Encoding.UTF8.GetString(output.Kernels.Span);
    }
}
