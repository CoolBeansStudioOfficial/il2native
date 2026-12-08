// Stack slots of different kinds at a join (ECMA-335 III.1.8.1.3): int32 with native int merges to native int, float32
// with float64 to float64, whichever way comes first (dotnet/runtime src/tests JIT/Methodical, JIT/Regression;
// IL2NATIVE_NO_STACK_WIDENING refuses them)
// IL2NATIVE_STACK_WIDENING_BREAK=1 (a float32 widened through an int32) loses the fractions.
.assembly extern System.Runtime { }
.assembly extern System.Console { }
.assembly fil03_stack_merge { }

.class public abstract sealed P extends [System.Runtime]System.Object
{
  // (the narrow kind first, then the wide one)
  .method static float64 F48(bool b) { ldarg.0 brfalse.s L1 ldc.r4 1.1 br.s J L1: ldc.r8 2.2 J: ret }
  // (the wide kind first)
  .method static float64 F84(bool b) { ldarg.0 brfalse.s L1 ldc.r8 3.3 br.s J L1: ldc.r4 4.4 J: ret }
  // (a float32 result: the merged double stored to a float32 local)
  .method static float32 F84s(bool b) { .locals init (float32 f) ldarg.0 brfalse.s L1 ldc.r8 5.5 br.s J L1: ldc.r4 6.6 J: stloc.0 ldloc.0 ret }
  .method static native int IP(bool b, native int p) { ldarg.0 brfalse.s L1 ldc.i4.s -7 br.s J L1: ldarg.1 J: ldc.i4.1 add ret }
  .method static native int PI(bool b, native int p) { ldarg.0 brfalse.s L1 ldarg.1 br.s J L1: ldc.i4 100 J: ret }
  // (three ways in, two slots: int32, native int, int32; float32, float32, float64)
  .method static float64 Three(int32 k, native int p)
  {
    .locals init (float64 f)
    ldarg.0 switch (A, B)
    ldc.i4.1 ldc.r4 0.25 br.s J
    A: ldarg.1 ldc.r4 0.5 br.s J
    B: ldc.i4.3 ldc.r8 0.125
    J: stloc.0 conv.r8 ldloc.0 add ret
  }
  .method static void Main()
  {
    .entrypoint
    ldc.i4.1 call float64 P::F48(bool) call void [System.Console]System.Console::WriteLine(float64)
    ldc.i4.0 call float64 P::F48(bool) call void [System.Console]System.Console::WriteLine(float64)
    ldc.i4.1 call float64 P::F84(bool) call void [System.Console]System.Console::WriteLine(float64)
    ldc.i4.0 call float64 P::F84(bool) call void [System.Console]System.Console::WriteLine(float64)
    ldc.i4.1 call float32 P::F84s(bool) call void [System.Console]System.Console::WriteLine(float32)
    ldc.i4.0 call float32 P::F84s(bool) call void [System.Console]System.Console::WriteLine(float32)
    ldc.i4.1 ldc.i4 50 conv.i call native int P::IP(bool, native int) conv.i8 call void [System.Console]System.Console::WriteLine(int64)
    ldc.i4.0 ldc.i4 50 conv.i call native int P::IP(bool, native int) conv.i8 call void [System.Console]System.Console::WriteLine(int64)
    ldc.i4.1 ldc.i4 60 conv.i call native int P::PI(bool, native int) conv.i8 call void [System.Console]System.Console::WriteLine(int64)
    ldc.i4.0 ldc.i4 60 conv.i call native int P::PI(bool, native int) conv.i8 call void [System.Console]System.Console::WriteLine(int64)
    ldc.i4.0 ldc.i4.s 20 conv.i call float64 P::Three(int32, native int) call void [System.Console]System.Console::WriteLine(float64)
    ldc.i4.1 ldc.i4.s 20 conv.i call float64 P::Three(int32, native int) call void [System.Console]System.Console::WriteLine(float64)
    ldc.i4.5 ldc.i4.s 20 conv.i call float64 P::Three(int32, native int) call void [System.Console]System.Console::WriteLine(float64)
    ret
  }
}
