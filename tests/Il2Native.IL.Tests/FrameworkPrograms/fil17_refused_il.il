// IL .NET's JIT refuses at run time, from dotnet/runtime src/tests: a load of a literal field (MissingFieldException "Field
// not found", Importer.Literal), localloc with values under it (InvalidProgramException); and what it accepts: a branch on
// an object compared with a native int, mkrefany of an unmanaged pointer.
.assembly extern System.Runtime { }
.assembly extern System.Console { }
.assembly fil17 { }
.class public P extends [System.Runtime]System.Object
{
  .method static bool NeObj(object o) { ldarg.0 ldc.i4.0 conv.i bne.un.s T ldc.i4.0 ret T: ldc.i4.1 ret }
  .method static bool CgtObj(object o) { ldarg.0 ldc.i4.0 conv.i cgt.un ret }
  .method static int32 Loc(int32 a) { .maxstack 4 .locals init (int32* p) ldarg.0 ldc.i4.8 localloc stloc.0 ldloc.0 ldc.i4.5 stind.i4 ldloc.0 ldind.i4 add ret }
  .method static int32 Ref() { .maxstack 2 .locals init (int32 x, typedref t) ldc.i4.7 stloc.0 ldloca.s 0 conv.u mkrefany [System.Runtime]System.Int32 stloc.1 ldloc.1 refanyval [System.Runtime]System.Int32 ldind.i4 ret }
  .method static float64 E() { ldsfld float64 [System.Runtime]System.Math::E ret }
  .method static void Main()
  {
    .entrypoint
    .maxstack 3
    ldnull call bool P::NeObj(object) call void [System.Console]System.Console::WriteLine(bool)
    ldstr "x" call bool P::CgtObj(object) call void [System.Console]System.Console::WriteLine(bool)
    call int32 P::Ref() call void [System.Console]System.Console::WriteLine(int32)
    .try { call float64 P::E() call void [System.Console]System.Console::WriteLine(float64) leave.s X } catch [System.Runtime]System.Exception { callvirt instance string [System.Runtime]System.Object::ToString() call void [System.Console]System.Console::WriteLine(string) leave.s X }
    X: nop
    .try { ldc.i4.3 call int32 P::Loc(int32) call void [System.Console]System.Console::WriteLine(int32) leave.s Y } catch [System.Runtime]System.Exception { callvirt instance string [System.Runtime]System.Object::ToString() call void [System.Console]System.Console::WriteLine(string) leave.s Y }
    Y: ret
  }
}
