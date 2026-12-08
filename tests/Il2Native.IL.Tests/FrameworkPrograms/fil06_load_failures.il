// A method that names an assembly, a type or a member that does not load compiles to a body that throws .NET's
// exception when called (Lower/ThrowingBodies.cs): FileNotFoundException with CoreCLR's message for a missing assembly,
// TypeLoadException, MissingMethodException, MissingFieldException; the program's other code runs (Roslyn's
// ExtensionIndexersTests reference an assembly 'missing'; dotnet/runtime src/tests Loader/classloader)
// IL2NATIVE_THROWING_BODIES_BREAK=1 (every throwing body an InvalidProgramException) prints other exceptions.
.assembly extern System.Runtime { }
.assembly extern System.Console { }
.assembly extern missing { .ver 1:2:3:4 }
.assembly fil06_load_failures { }

.class public abstract sealed P extends [System.Runtime]System.Object
{
  .method static int32 UseMissingAssembly() noinlining { call int32 [missing]Gone::F() ret }
  .method static int32 UseMissingType() noinlining { call int32 [System.Runtime]System.NoSuchTypeHere::F() ret }
  .method static void UseMissingMethod() noinlining { call void [System.Runtime]System.GC::NoSuchMethodHere() ret }
  .method static int32 UseMissingField() noinlining { ldsfld int32 [System.Runtime]System.GC::noSuchFieldHere ret }
  .method static void Report(class [System.Runtime]System.Exception e)
  {
    ldarg.0 callvirt instance class [System.Runtime]System.Type [System.Runtime]System.Object::GetType() callvirt instance string [System.Runtime]System.Type::get_FullName()
    call void [System.Console]System.Console::WriteLine(string)
    ret
  }
  .method static void Main()
  {
    .entrypoint
    ldstr "start" call void [System.Console]System.Console::WriteLine(string)
    .try { call int32 P::UseMissingAssembly() call void [System.Console]System.Console::WriteLine(int32) leave.s A }
    catch [System.Runtime]System.Exception
    {
      dup call void P::Report(class [System.Runtime]System.Exception)
      callvirt instance string [System.Runtime]System.Exception::get_Message() call void [System.Console]System.Console::WriteLine(string)
      leave.s A
    }
    A:
    .try { call int32 P::UseMissingType() call void [System.Console]System.Console::WriteLine(int32) leave.s B }
    catch [System.Runtime]System.Exception { call void P::Report(class [System.Runtime]System.Exception) leave.s B }
    B:
    .try { call void P::UseMissingMethod() leave.s C }
    catch [System.Runtime]System.Exception { call void P::Report(class [System.Runtime]System.Exception) leave.s C }
    C:
    .try { call int32 P::UseMissingField() call void [System.Console]System.Console::WriteLine(int32) leave.s D }
    catch [System.Runtime]System.Exception { call void P::Report(class [System.Runtime]System.Exception) leave.s D }
    D:
    ldstr "end" call void [System.Console]System.Console::WriteLine(string)
    ret
  }
}
