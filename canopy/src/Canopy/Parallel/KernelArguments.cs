using System.Text.RegularExpressions;

namespace Canopy.Parallel;

/// <summary>
/// That a command's kernel is given every number that its text reads. One that is given fewer reads what another left there, which on
/// one card gives a wrong result and on another loses the device. So a recording looks at each before it takes it, in a build for debugging, which
/// is what the tests run.
/// </summary>
sealed partial class KernelArguments
{
    /// <summary>How many numbers each text reads, so that each is looked through once.</summary>
    readonly Dictionary<string, int> read = new(ReferenceEqualityComparer.Instance);

    // Only places that are written as a number: what a kernel works out while it runs cannot be seen here.
    [GeneratedRegex(@"\b(?:(?:at|words|wides|bytes|arg)\(|script\[)(\d+)u?[\)\]]")]
    private static partial Regex Places();

    // What a line reads only if a number that is given says that there is so much, such as the second word of a key or the last of many columns.
    [GeneratedRegex(@"\bif \((?:arg\(|script\[)\d+u?[\)\]] [^\n]*")]
    private static partial Regex Asked();

    [System.Diagnostics.Conditional("DEBUG")]
    public void Check(string command, int given)
    {
        if (!read.TryGetValue(command, out var needed))
        {
            var always = Asked().Replace(command, "");
            foreach (var place in Places().EnumerateMatches(always))
            {
                var text = always.AsSpan(place.Index, place.Length);
                var first = text.IndexOfAnyInRange('0', '9');
                needed = Math.Max(needed, int.Parse(text[first..].TrimEnd("u)]"), System.Globalization.CultureInfo.InvariantCulture) + 1);
            }

            read.Add(command, needed);
        }

        if (given < needed) throw new InvalidOperationException($"A kernel is given {given} numbers and reads {needed}: {command}");
    }
}
