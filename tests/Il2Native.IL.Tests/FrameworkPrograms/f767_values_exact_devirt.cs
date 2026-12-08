// Devirtualization by exact type (Reach/ProgramFacts.cs Devirtualize, IL2NATIVE_NO_EXACT_DEVIRT): every Speak call's receiver is
// a Dog the values know exactly (a new object, directly or through a variable), so the calls are Dog.Speak's and Cat.Speak is
// never marked though Cat is constructed (check 767); Eat's receiver is a Dog or a Cat, so both of its implementations stay
// (the twin). GetType() is always a RuntimeType: its ToString is RuntimeType's, never Noisy's (IL2NATIVE_NO_GETTYPE_EXACT).
// A receiver that is null or a Dog (Typed) stays a dispatch, and throws NullReferenceException. The output is .NET's.
// IL2NATIVE_EXACT_DEVIRT_BREAK=1 (the call goes to the declared method) and IL2NATIVE_GETTYPE_EXACT_BREAK=1 (GetType()'s
// value taken as a string) answer other text.
using System;

class Animal
{
    public virtual string Speak() => "...";
    public virtual string Eat() => "food";
}
class Dog : Animal
{
    public override string Speak() => "woof";
    public override string Eat() => "bone";
}
class Cat : Animal
{
    public override string Speak() => "meow";
    public override string Eat() => "fish";
}
class Noisy
{
    public override string ToString() => "noisy";
}
interface IName { string Name(); }
sealed class Named : IName { public string Name() => "named"; }

static class Program
{
    static Animal Pick(int i) => i == 0 ? new Dog() : new Cat();
    static object Thing(int i) => i == 0 ? new Noisy() : new Dog();

    static void Main()
    {
        Animal d = new Dog();
        Console.WriteLine(d.Speak());
        Console.WriteLine(new Dog().Speak());
        Console.WriteLine(Pick(0).Eat() + " " + Pick(1).Eat());
        Console.WriteLine(Thing(0).GetType().ToString() + " " + Thing(1).GetType().Name);
        IName n = new Named();
        Console.WriteLine(n.Name());
        Animal maybe = Environment.GetCommandLineArgs().Length > 1000 ? new Dog() : null;
        try { Console.WriteLine(maybe.Eat()); }
        catch (NullReferenceException) { Console.WriteLine("null receiver throws"); }
    }
}
