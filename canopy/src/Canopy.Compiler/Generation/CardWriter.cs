using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Rules;
using Canopy.Compiler.WebGpu;

namespace Canopy.Compiler.Generation;

/// <summary>Has Canopy's own rules write the kernels of the WebGPU back end.</summary>
static class CardWriter
{
    public static IReadOnlyList<string> Write(IReadOnlyList<(IReadOnlyList<CodeLine> Lines, bool IsShared)> kernels, int slots)
    {
        if (kernels.Count == 0) return [];
        var input = new WgslWriting.Input();
        var instructions = new Instructions(input.Bytes, input.Instruction, input.Operand);
        foreach (var (lines, isShared) in kernels) input.CardKernel.Add(new(instructions.Add(lines), isShared, slots));

        // The library's functions, by the names that the rules have for them.
        var parts = WgslLibrary.Parts;
        var places = input.LibraryText.Reserve(parts.Count);
        for (var i = 0; i < parts.Count; i++)
            input.LibraryText[places[i]] = new(
                Enum.Parse<LibraryPart>(parts[i].Name.Replace("_", ""), ignoreCase: true), instructions.Bytes(parts[i].Text), instructions.Bytes(WgslKernels.Atomic(parts[i].Text)),
                input.LibraryNeed.AddRange([.. parts[i].Needs.Select(n => new LibraryNeed(places[n]))]));
        var result = WgslWriting.Run(input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var (texts, at) = (new List<string>(), 0);
        var sizes = output.KernelSize.ToDictionary(s => s.Kernel.Index, s => (int)s.Bytes);
        for (var i = 0; i < kernels.Count; i++)
        {
            var size = sizes.GetValueOrDefault(i);
            texts.Add(Encoding.UTF8.GetString(output.Kernels.Span.Slice(at, size)));
            at += size;
        }

        return texts;
    }
}
