// The receiver of an implementation reached through a slot is an object of a constructed type the slot resolves to it on
// (DispatchFacts.Arguments, RoundFacts' exact this): Shape.Describe, which only Square inherits (Circle overrides it), calls
// Name() on a Square, so Circle.Name, reached only that way, is never marked (IL2NATIVE_NO_IMPL_RECEIVERS=1: it is). The twin:
// Animal.Greet is inherited by both Dog and Cow, so its Sound() keeps both.
using System;
using System.Runtime.CompilerServices;

abstract class Shape
{
    public virtual string Describe() => "a shape called " + Name();
    public virtual string Name() => "shape";
}
sealed class Square : Shape { public override string Name() => "square"; }
sealed class Circle : Shape
{
    public override string Describe() => "round";
    public override string Name() => "circle";
}

abstract class Animal
{
    public virtual string Greet() => "the " + Sound();
    public abstract string Sound();
}
sealed class Dog : Animal { public override string Sound() => "woof"; }
sealed class Cow : Animal { public override string Sound() => "moo"; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static Shape MakeShape(int i) => i == 0 ? new Square() : new Circle();
    [MethodImpl(MethodImplOptions.NoInlining)] static Animal MakeAnimal(int i) => i == 0 ? new Dog() : new Cow();

    static void Main(string[] args)
    {
        for (int i = 0; i < 2; i++)
        {
            Console.WriteLine(MakeShape(i + args.Length).Describe());
            Console.WriteLine(MakeAnimal(i + args.Length).Greet());
        }
    }
}
