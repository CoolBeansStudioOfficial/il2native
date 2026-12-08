// A loop that makes a span over a struct's array twice in one statement (`a.Items.ToArray().Concat(b.Items.ToArray())`):
// Roslyn gives both spans one ReadOnlySpan<int> temp, so the byref-like local is written twice per iteration. Main kept,
// for every read of that local, everything ever written into it, so a base made later in the iteration was live at the
// loop's head too, and a count moved on the wrong value: the Distinct iterator's source was freed before ToArray read it
// (ArgumentNullException in HashSet's constructor). Reported by design-lead-5 from the self-hosted build (Groups.cs
// BuildGraph). .NET prints 4 and 4.
using System; using System.Collections.Generic; using System.Linq;
readonly struct Set { readonly int[]? _a; public Set(int[] a) { _a = a.Length == 0 ? null : a; } public ReadOnlySpan<int> Items => _a ?? []; public int Count => _a?.Length ?? 0; }
static class P { static Set? Holds(int k) => k == 0 ? null : k == 1 ? default(Set) : new Set(new[] { 1, 2, 4, 6 });
 static void Main() { for (int k = 1; k < 3; k++) { Set? hs = Holds(k); if (hs is { } hsv && Holds(2) is { } wild) hs = new Set(hsv.Items.ToArray().Concat(wild.Items.ToArray()).Distinct().ToArray()); else hs = null; Console.WriteLine(hs?.Count); } } }
