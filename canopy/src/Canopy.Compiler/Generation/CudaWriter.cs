using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Generation;

/// <summary>Has Canopy's own rules write the kernels of the CUDA back end, in the C that <see cref="Canopy.Cuda.PtxWriter"/> reads.</summary>
static class CudaWriter
{
    public static IReadOnlyList<string> Write(IReadOnlyList<IReadOnlyList<CodeLine>> kernels)
    {
        if (kernels.Count == 0) return [];
        var input = new CudaWriting.Input();
        var instructions = new Instructions(input.Bytes, input.Instruction, input.Operand);
        foreach (var lines in kernels) input.CardKernel.Add(new(instructions.Add(lines), false, 0));
        var result = CudaWriting.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var (texts, at) = (new List<string>(), 0);
        foreach (var size in output.KernelSize)
        {
            texts.Add(Encoding.UTF8.GetString(output.Kernels.Span.Slice(at, (int)size.Bytes)));
            at += (int)size.Bytes;
        }

        return texts;
    }
}
