// IL jmp (ECMA-335 III.3.37): control goes to another method of the same signature with this method's arguments,
// and its value is this method's (dotnet/runtime src/tests JIT/Directed/perffix, callconv; IL2NATIVE_NO_JMP refuses it)
// IL2NATIVE_JMP_BREAK=1 (the arguments as the method was called, not as a starg left them) gives SumVia the wrong sum.
.assembly extern System.Runtime { }
.assembly extern System.Console { }
.assembly fil01_jmp { }

.class public sequential sealed Pair extends [System.Runtime]System.ValueType
{
  .field public int32 A
  .field public int64 B
}

.class public Counter extends [System.Runtime]System.Object
{
  .field public int32 N
  .method public specialname rtspecialname instance void .ctor() { ldarg.0 call instance void [System.Runtime]System.Object::.ctor() ret }
  .method public instance int32 Bump(int32 by) { ldarg.0 ldarg.0 ldfld int32 Counter::N ldarg.1 add stfld int32 Counter::N ldarg.0 ldfld int32 Counter::N ret }
  // (an instance method's jmp passes this too)
  .method public instance int32 BumpVia(int32 by) { jmp instance int32 Counter::Bump(int32) }
  .method public virtual instance string ToString() { ldstr "Counter " ldarg.0 ldflda int32 Counter::N call instance string [System.Runtime]System.Int32::ToString() call string [System.Runtime]System.String::Concat(string, string) ret }
}

.class public abstract sealed P extends [System.Runtime]System.Object
{
  .method static int32 Sum(int32 a, int32 b, float64 c) { ldarg.0 ldarg.1 add conv.r8 ldarg.2 add conv.i4 ret }
  // (the arguments as the method left them: a starg before the jmp is what the target sees)
  .method static int32 SumVia(int32 a, int32 b, float64 c) { ldarg.0 ldc.i4.s 10 mul starg.s a jmp int32 P::Sum(int32, int32, float64) }
  .method static int64 Width(valuetype Pair p) { ldarga.s p ldfld int32 Pair::A conv.i8 ldarga.s p ldfld int64 Pair::B add ret }
  .method static int64 WidthVia(valuetype Pair p) { jmp int64 P::Width(valuetype Pair) }
  .method static void Say(string s) { ldstr "say: " ldarg.0 call string [System.Runtime]System.String::Concat(string, string) call void [System.Console]System.Console::WriteLine(string) ret }
  .method static void SayVia(string s) { jmp void P::Say(string) }
  .method static void Fail(string s) { ldarg.0 newobj instance void [System.Runtime]System.InvalidOperationException::.ctor(string) throw }
  .method static void FailVia(string s) { jmp void P::Fail(string) }

  .method static void Main()
  {
    .entrypoint
    .locals init (valuetype Pair p, class Counter c)
    ldc.i4.3 ldc.i4.4 ldc.r8 0.5 call int32 P::SumVia(int32, int32, float64) call void [System.Console]System.Console::WriteLine(int32)
    ldloca.s p ldc.i4.7 stfld int32 Pair::A
    ldloca.s p ldc.i8 5000000000 stfld int64 Pair::B
    ldloc.0 call int64 P::WidthVia(valuetype Pair) call void [System.Console]System.Console::WriteLine(int64)
    ldstr "hello" call void P::SayVia(string)
    newobj instance void Counter::.ctor() stloc.1
    ldloc.1 ldc.i4.5 callvirt instance int32 Counter::BumpVia(int32) pop
    ldloc.1 ldc.i4.6 callvirt instance int32 Counter::BumpVia(int32) call void [System.Console]System.Console::WriteLine(int32)
    ldloc.1 callvirt instance string [System.Runtime]System.Object::ToString() call void [System.Console]System.Console::WriteLine(string)
    .try
    {
      ldstr "thrown through a jmp" call void P::FailVia(string)
      leave.s done
    }
    catch [System.Runtime]System.InvalidOperationException
    {
      callvirt instance string [System.Runtime]System.Exception::get_Message() call void [System.Console]System.Console::WriteLine(string)
      leave.s done
    }
    done: ret
  }
}
