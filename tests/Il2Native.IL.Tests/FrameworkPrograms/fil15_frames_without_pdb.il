// A module without a PDB (ilasm writes none) still has its frames' methods (StackFrame.GetMethod: .NET reads them from
// metadata; IL2NATIVE_NO_PDBLESS_FRAMES=1 drops them), and a class state machine's frames name its MoveNext, not its
// constructor (FrameMethods.cs; VB's async methods, Roslyn's AsyncTests.CatchInAsyncStateMachine).
.assembly extern System.Runtime { }
.assembly extern System.Console { }
.assembly extern System.Diagnostics.StackTrace { }
.assembly frames { }
.class public C extends [System.Runtime]System.Object
{
  .class nested private auto ansi sealed SM extends [System.Runtime]System.Object
    implements [System.Runtime]System.Runtime.CompilerServices.IAsyncStateMachine
  {
    .custom instance void [System.Runtime]System.Runtime.CompilerServices.CompilerGeneratedAttribute::.ctor() = ( 01 00 00 00 )
    .field public class [System.Runtime]System.Exception caught
    .method public hidebysig specialname rtspecialname instance void .ctor()
    {
      ldarg.0 call instance void [System.Runtime]System.Object::.ctor() ret
    }
    .method public final hidebysig newslot virtual instance void MoveNext()
    {
      .override [System.Runtime]System.Runtime.CompilerServices.IAsyncStateMachine::MoveNext
      .maxstack 2
      .locals init (class [System.Runtime]System.Exception V_0)
      .try
      {
        call object C::F()
        pop
        leave.s DONE
      }
      catch [System.Runtime]System.Exception
      {
        stloc.0
        ldarg.0 ldloc.0 stfld class [System.Runtime]System.Exception C/SM::caught
        leave.s DONE
      }
      DONE: ret
    }
    .method private final hidebysig newslot virtual instance void SetStateMachine(class [System.Runtime]System.Runtime.CompilerServices.IAsyncStateMachine m)
    {
      .override [System.Runtime]System.Runtime.CompilerServices.IAsyncStateMachine::SetStateMachine
      ret
    }
  }
  .method public static object F() noinlining
  {
    ldstr "bad" newobj instance void [System.Runtime]System.ArgumentException::.ctor(string) throw
  }
  .method public static class [System.Runtime]System.Exception M()
  {
    .custom instance void [System.Runtime]System.Runtime.CompilerServices.AsyncStateMachineAttribute::.ctor(class [System.Runtime]System.Type) = ( 01 00 04 43 2B 53 4D 00 00 )
    .maxstack 2
    .locals init (class C/SM V_0)
    newobj instance void C/SM::.ctor() stloc.0
    ldloc.0 callvirt instance void C/SM::MoveNext()
    ldloc.0 ldfld class [System.Runtime]System.Exception C/SM::caught
    ret
  }
  .method public static void Main()
  {
    .entrypoint
    .maxstack 3
    .locals init (class [System.Diagnostics.StackTrace]System.Diagnostics.StackFrame[] V_0, int32 V_1, class [System.Runtime]System.Reflection.MethodBase V_2)
    call class [System.Runtime]System.Exception C::M()
    newobj instance void [System.Diagnostics.StackTrace]System.Diagnostics.StackTrace::.ctor(class [System.Runtime]System.Exception)
    callvirt instance class [System.Diagnostics.StackTrace]System.Diagnostics.StackFrame[] [System.Diagnostics.StackTrace]System.Diagnostics.StackTrace::GetFrames()
    stloc.0
    ldc.i4.0 stloc.1
    br.s TEST
    LOOP:
    ldloc.0 ldloc.1 ldelem.ref
    callvirt instance class [System.Runtime]System.Reflection.MethodBase [System.Diagnostics.StackTrace]System.Diagnostics.StackFrame::GetMethod()
    stloc.2
    ldloc.2 callvirt instance class [System.Runtime]System.Type [System.Runtime]System.Reflection.MemberInfo::get_DeclaringType()
    callvirt instance string [System.Runtime]System.Type::get_FullName()
    ldstr "."
    ldloc.2 callvirt instance string [System.Runtime]System.Reflection.MemberInfo::get_Name()
    call string [System.Runtime]System.String::Concat(string, string, string)
    call void [System.Console]System.Console::WriteLine(string)
    ldloc.1 ldc.i4.1 add stloc.1
    TEST: ldloc.1 ldloc.0 ldlen conv.i4 blt.s LOOP
    ret
  }
}
