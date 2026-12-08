// IL ckfinite (ECMA-335 III.3.20): the value when it is finite, else ArithmeticException, for float32 and float64
// (dotnet/runtime src/tests JIT/IL_Conformance/Old/Conformance_Base/ckfinite_r4, ckfinite_r8)
.assembly extern System.Runtime { }
.assembly extern System.Console { }
.assembly fil02_ckfinite { }

.class public abstract sealed P extends [System.Runtime]System.Object
{
  .method static float64 Check8(float64 x) { ldarg.0 ckfinite ret }
  .method static float32 Check4(float32 x) { ldarg.0 ckfinite ret }
  .method static void Try8(float64 x)
  {
    .try
    {
      ldarg.0 call float64 P::Check8(float64) call void [System.Console]System.Console::WriteLine(float64)
      leave.s done
    }
    catch [System.Runtime]System.ArithmeticException
    {
      callvirt instance class [System.Runtime]System.Type [System.Runtime]System.Object::GetType() callvirt instance string [System.Runtime]System.Reflection.MemberInfo::get_Name()
      call void [System.Console]System.Console::WriteLine(string)
      leave.s done
    }
    done: ret
  }
  .method static void Try4(float32 x)
  {
    .try
    {
      ldarg.0 call float32 P::Check4(float32) call void [System.Console]System.Console::WriteLine(float32)
      leave.s done
    }
    catch [System.Runtime]System.ArithmeticException
    {
      callvirt instance class [System.Runtime]System.Type [System.Runtime]System.Object::GetType() callvirt instance string [System.Runtime]System.Reflection.MemberInfo::get_Name()
      call void [System.Console]System.Console::WriteLine(string)
      leave.s done
    }
    done: ret
  }
  .method static void Main()
  {
    .entrypoint
    ldc.r8 1.5 call void P::Try8(float64)
    ldc.r8 -0.0 call void P::Try8(float64)
    ldc.r8 1.7976931348623157e308 call void P::Try8(float64)
    ldc.r8 4.9e-324 call void P::Try8(float64)
    ldc.r8 (00 00 00 00 00 00 F0 7F) call void P::Try8(float64)
    ldc.r8 (00 00 00 00 00 00 F0 FF) call void P::Try8(float64)
    ldc.r8 (00 00 00 00 00 00 F8 7F) call void P::Try8(float64)
    ldc.r4 2.25 call void P::Try4(float32)
    ldc.r4 3.4028235e38 call void P::Try4(float32)
    ldc.r4 (00 00 80 7F) call void P::Try4(float32)
    ldc.r4 (00 00 C0 7F) call void P::Try4(float32)
    // (a sum that overflows to infinity, checked)
    ldc.r8 1.7976931348623157e308 ldc.r8 1.7976931348623157e308 add call void P::Try8(float64)
    ret
  }
}
