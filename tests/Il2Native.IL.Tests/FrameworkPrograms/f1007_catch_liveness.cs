// Liveness over exception edges (Ir/LiveSets.cs, the bit-set solution Ownership and the memory plan use): a value made before
// a try and used only in its catch is live all through the try, since any call in it may throw there. Junk of the same size
// is made inside the try before the throw, so an object let go too early has its memory reused before the catch reads it.
// IL2NATIVE_NO_FAST_LIVENESS=1: the pass-by-pass solution, the same sets.
// IL2NATIVE_FAST_LIVENESS_BREAK=1 (exception successors left out of a block's live-out) frees the catch's objects too early.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Note { public string Text; public int N; public Note(string t, int n) { Text = t; N = n; } }

static class Program
{
    static readonly List<Note> s_junk = new();
    [MethodImpl(MethodImplOptions.NoInlining)] static void Junk() { for (int i = 0; i < 6; i++) s_junk.Add(new Note("junk" + i, -i)); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Fail(int k) { if (k >= 0) throw new InvalidOperationException("k" + k); }
    [MethodImpl(MethodImplOptions.NoInlining)] static Note Make(int k) => new Note("note" + k, k * 11);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Run(int k)
    {
        var note = Make(k);
        var other = Make(k + 1);
        try
        {
            Junk();
            Fail(k);
            return "no throw " + other.N;
        }
        catch (InvalidOperationException e)
        {
            Junk();
            return e.Message + " " + note.Text + " " + note.N;
        }
    }

    static int Main()
    {
        for (int k = 0; k < 3; k++) Console.WriteLine(Run(k));
        Console.WriteLine(Run(-1));
        s_junk.Clear();
        return 0;
    }
}
