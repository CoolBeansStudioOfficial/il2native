// The same lookup supplies a callable constructor when it is invoked.
using System;

sealed class Candidate
{
    public Candidate() => Console.WriteLine("constructed");
}

static class Program
{
    static void Main() => Console.WriteLine(typeof(Candidate).GetConstructor(Type.EmptyTypes)!.Invoke(null).GetType().Name);
}
