using Canopy;

namespace IL2Native.Front;

/// <summary>What follows an instruction's code.</summary>
public enum OperandKind : byte { None, One, Two, Four, Eight, Token, NearTarget, FarTarget, Targets }

/// <summary>Where control goes after an instruction. A leave also drops everything on the stack.</summary>
public enum Control : byte { Next, Jump, Either, Leave, Return, End }

/// <summary>What kind of value the stack holds (ECMA-335, III.1.1).</summary>
public enum StackKind : byte { None, Int32, Int64, Native, Float, Reference, Object, Struct }

/// <summary>What an instruction does that its other columns cannot say.</summary>
public enum Special : byte { None, Copy, Load, Store, Address, LoadArgument, StoreArgument, ArgumentAddress, Call, Create, Arithmetic, Member }

/// <summary>What is so of every use of an instruction.</summary>
/// <param name="Size">Its bytes with its operand. The targets of a switch are not among them.</param>
/// <param name="Pops">How many values it takes from the stack. A call takes more, and a return what the method returns.</param>
/// <param name="Slot">The number of the variable if it is part of the instruction, or -1.</param>
[Table] public readonly partial record struct Opcode(OperandKind Operand, Control Control, Special Special, StackKind Result, int Size, int Pops, int Pushes, int Slot);

/// <summary>The numbers from zero, for whatever needs a row for each.</summary>
[Table] public readonly partial record struct Number(int Value);

/// <summary>All instructions by their code: those of one byte and those that begin with 0xFE.</summary>
[Table] public readonly partial record struct Format(Range<Opcode> Short, Range<Opcode> Long, Range<Number> Numbers);

/// <summary>A method definition.</summary>
[Table] public readonly partial record struct Method(bool IsRoot);

/// <summary>A method that runs instead of another one if an object says so.</summary>
[Table] public readonly partial record struct Replacement(Ref<Method> Slot, Ref<Method> Target);

/// <summary>A method's IL.</summary>
/// <param name="Module">The assembly whose tokens it uses.</param>
[Table] public readonly partial record struct Body(Ref<Format> Format, Ref<Method> Method, Range<byte> Code, Range<Clause> Clauses, int Module, int MaxStack, bool Returns);

/// <summary>Where a handler begins, and whether it begins with the exception on the stack.</summary>
[Table] public readonly partial record struct Clause(int Start, bool HasException);

/// <summary>What a token means.</summary>
/// <param name="Method">The method definition it leads to, if it is one.</param>
/// <param name="Arguments">For a method, how many values a call takes, with the object it is called on.</param>
/// <param name="Kind">What a call or a field gives, or none.</param>
[Table] public readonly partial record struct Token(int Module, int Value, Ref<Method>? Method, int Arguments, StackKind Kind);
