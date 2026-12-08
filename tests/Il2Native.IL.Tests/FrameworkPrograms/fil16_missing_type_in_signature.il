// A type missing from its assembly in an unused field's and an unused method's signature does not stop the compile: .NET
// loads the class without it (EcmaType.GetFields leaves the field out, IL2NATIVE_NO_SKIP_UNLOADABLE_FIELDS=1 keeps it), and
// only the method that names it throws, with the assembly's display name (Roslyn runners whose VB case names My.User).
.assembly extern System.Runtime { }
.assembly extern System.Console { }
.assembly fil16 { }
.class public Holder extends [System.Runtime]System.Object
{
  .field public class [System.Runtime]Nope.Missing f
  .method public hidebysig specialname rtspecialname instance void .ctor() { ldarg.0 call instance void [System.Runtime]System.Object::.ctor() ret }
  .method public hidebysig newslot virtual instance class [System.Runtime]Nope.Missing Get() { ldnull ret }
  .method public hidebysig newslot virtual instance void Use(class [System.Runtime]Nope.Missing x) { ret }
  .method public hidebysig newslot virtual instance string Name() { ldstr "holder" ret }
  .method public static void Touch() { newobj instance void Holder::.ctor() callvirt instance class [System.Runtime]Nope.Missing Holder::Get() pop ret }
}
.class public P extends [System.Runtime]System.Object
{
  .method public static void Main()
  {
    .entrypoint
    .maxstack 2
    newobj instance void Holder::.ctor()
    callvirt instance string Holder::Name()
    call void [System.Console]System.Console::WriteLine(string)
    .try { call void Holder::Touch() leave.s E } catch [System.Runtime]System.Exception { callvirt instance string [System.Runtime]System.Object::ToString() call void [System.Console]System.Console::WriteLine(string) leave.s E }
    E: ret
  }
}
