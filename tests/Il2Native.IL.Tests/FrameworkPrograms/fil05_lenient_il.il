// IL that ECMA-335's stack typing refuses but CoreCLR's importer takes, as dotnet/runtime's src/tests write it
// (JIT/Directed/PREFIX, JIT/jit64/opt/lim, JIT/Methodical/casts/SEH, JIT/Regression/JitBlue/DevDiv_*):
// an object compared with a native int or an int32, an int32 as an address, int64 with int32 or native int operands,
// a byref plus an int64, implicit int64/int32 stores, a 64-bit shift amount (IL2NATIVE_NO_LENIENT_IL refuses them)
// IL2NATIVE_LENIENT_IL_BREAK=1 (int32 operands of int64 operations extended the other way) prints other values.
.assembly extern System.Runtime { }
.assembly extern System.Console { }
.assembly fil05_lenient_il { }

.class public abstract sealed P extends [System.Runtime]System.Object
{
  .field public static int32 k
  .method static void Show(string s, int64 v) { ldarg.0 ldarg.1 box [System.Runtime]System.Int64 call string [System.Runtime]System.String::Concat(object, object) call void [System.Console]System.Console::WriteLine(string) ret }

  .method static void Main()
  {
    .entrypoint
    .locals init (object o, int64 wide, int32 narrow, int32 i, int32 dead, int32 cell)
    // (an object against a native int zero and an int32 zero)
    ldstr "x" stloc.0
    ldstr "obj != (native int)0: " ldloc.0 ldc.i4.0 conv.i cgt.un conv.i8 call void P::Show(string, int64)
    ldstr "null == 0: " ldnull ldc.i4.0 ceq conv.i8 call void P::Show(string, int64)
    ldloc.0 ldc.i4.0 beq.s IsNull
    ldstr "not null (beq against int32 0)" call void [System.Console]System.Console::WriteLine(string)
  IsNull:
    // (an int32 as an address, on a path never taken: lim_001's shape)
    ldc.i4.5 stsfld int32 P::k
    ldc.i4.0 stloc.3
  Loop:
    ldloc.3 ldc.i4.3 bge.s LoopEnd
    ldloc.3 ldc.i4.1 add brtrue.s Skip
    ldsfld int32 P::k ldind.i4 stloc.s dead
  Skip:
    ldloc.3 ldc.i4.1 add stloc.3 br.s Loop
  LoopEnd:
    ldstr "dead: " ldloc.s dead conv.i8 call void P::Show(string, int64)
    // (int64 with int32 and native int operands: the narrower widened; unsigned ops zero-extend)
    ldstr "i8 xor i4: " ldc.i8 0x100000000 ldc.i4.m1 xor call void P::Show(string, int64)
    ldstr "i8 add i: " ldc.i8 10 ldc.i4.s -3 conv.i add call void P::Show(string, int64)
    ldstr "i8 div.un i4: " ldc.i8 0x200000000 ldc.i4.m1 div.un call void P::Show(string, int64)
    // (a native int stored as an int64, sign-extended; an int64 stored as an int32, truncated)
    ldc.i4.s -9 conv.i stloc.1
    ldstr "native int to int64: " ldloc.1 call void P::Show(string, int64)
    ldc.i8 0x700000005 stloc.2
    ldstr "int64 to int32: " ldloc.2 conv.i8 call void P::Show(string, int64)
    // (a byref plus an int64)
    ldc.i4 1234 stloc.s cell
    ldstr "byref + int64: " ldloca.s cell ldc.i8 0 add ldind.i4 conv.i8 call void P::Show(string, int64)
    // (a shift by an int64 amount)
    ldstr "shl by int64: " ldc.i4.1 ldc.i8 4 shl conv.i8 call void P::Show(string, int64)
    ldstr "shr.un i8 by i8: " ldc.i8 -1 ldc.i8 60 shr.un call void P::Show(string, int64)
    ret
  }
}
