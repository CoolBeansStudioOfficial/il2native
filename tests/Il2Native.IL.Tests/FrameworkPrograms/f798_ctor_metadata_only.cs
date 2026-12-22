// A reflection record exposes the constructor's metadata without running it.
using System;

sealed class Candidate
{
    public Candidate() => Console.WriteLine("constructor unexpectedly ran");
}

static class Program
{
    static void Main() => Console.WriteLine(typeof(Candidate).GetConstructor(Type.EmptyTypes)!.DeclaringType!.Name);
}
