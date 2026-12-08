// Program facts (Reach/RoundFacts.cs): an instance method's this is an object of exactly its owner only when that is
// the one class constructed among the owner and its subclasses; with a subclass constructed too it is only not null,
// and the virtual calls on this keep their dispatch.
// IL2NATIVE_EXACT_THIS_BREAK=1 (the rule broken: this is the owner's exact type whatever else is constructed) binds
// this.Speak() in the base's method to the base's own implementation: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

class Animal
{
    public virtual string Speak() => "...";
    [MethodImpl(MethodImplOptions.NoInlining)]
    public string Intro() => "I say " + Speak() + (this is Dog ? " (dog)" : "");
}
sealed class Dog : Animal { public override string Speak() => "woof"; }

static class P
{
    static void Main(string[] args)
    {
        Animal[] all = [new Animal(), new Dog()];
        foreach (var a in all) Console.WriteLine(a.Intro());
        Console.WriteLine(all[1 - args.Length].Intro().Length);
    }
}
