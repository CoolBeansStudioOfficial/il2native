using Internal.IL;
using Internal.IL.Stubs;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

/// <summary>A method whose IL .NET itself refuses (an invalid program, a vararg call, a type, member or assembly that does
/// not load) compiles to a body that throws .NET's exception for it when called, as CoreCLR's JIT throws it the first
/// time the method runs and NativeAOT compiles such a method (TypeSystemThrowingILEmitter): the rest of the program is
/// unaffected. The compile warns (IL2N3006) with the reason. IL2NATIVE_NO_THROWING_BODIES=1: the compile fails, as
/// before.</summary>
static class ThrowingBodies
{
    public static readonly bool Off = System.Environment.GetEnvironmentVariable("IL2NATIVE_NO_THROWING_BODIES") == "1";
    /// <summary>IL2NATIVE_THROWING_BODIES_BREAK=1 (SPEC 7 twin, the rule broken): every such body throws InvalidProgramException,
    /// whatever .NET throws for it (fil06 prints other exceptions).</summary>
    static readonly bool s_break = System.Environment.GetEnvironmentVariable("IL2NATIVE_THROWING_BODIES_BREAK") == "1";

    /// <summary>The import failed with an exception .NET throws at run time for the same IL (not a limit of this compiler:
    /// those are NotSupportedException, and stay compile errors).</summary>
    public static bool Applies(System.Exception e) => !Off && e is System.InvalidProgramException or System.BadImageFormatException or TypeSystemException;

    /// <summary>The body: `newobj Exception(message); throw` of the exception .NET throws (InvalidProgramException's own
    /// message, as CoreCLR's; a load failure's message as the type system formats it, which follows CoreCLR's).</summary>
    public static MethodIL Body(MethodDesc m, System.Exception e)
    {
        var ctx = m.Context;
        var (ns, name, message) = s_break ? ("System", "InvalidProgramException", (string?)null) : e switch
        {
            // (CoreCLR's messages where the type system's arguments give them)
            TypeSystemException.TypeLoadException { StringID: ExceptionStringID.ClassLoadGeneral } tl => ("System", "TypeLoadException", $"Could not load type '{tl.TypeName}' from assembly '{tl.AssemblyName}'."),
            TypeSystemException.TypeLoadException => ("System", "TypeLoadException", e.Message),
            TypeSystemException.MissingMethodException => ("System", "MissingMethodException", e.Message),
            TypeSystemException.MissingFieldException => ("System", "MissingFieldException", e.Message),
            TypeSystemException.FileNotFoundException fnf => ("System.IO", "FileNotFoundException", $"Could not load file or assembly '{fnf.Arguments[0]}'. The system cannot find the file specified.\n"),
            TypeSystemException.BadImageFormatException or System.BadImageFormatException => ("System", "BadImageFormatException", (string?)null),
            // (a vararg call: CoreCLR's message, SR.NotSupported_CallToVarArg)
            TypeSystemException.InvalidProgramException { StringID: ExceptionStringID.InvalidProgramVararg } => ("System", "InvalidProgramException", "Vararg calling convention not supported."),
            TypeSystemException.MarshalDirectiveException => ("System.Runtime.InteropServices", "MarshalDirectiveException", (string?)null),
            _ => ("System", "InvalidProgramException", (string?)null),
        };
        var ex = (MetadataType)ctx.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes(ns), System.Text.Encoding.UTF8.GetBytes(name));
        var emit = new ILEmitter();
        var c = emit.NewCodeStream();
        // (the constructor that takes the message, or the parameterless one; a loop, the LINQ budget: LinqChecks)
        MethodDesc? withMessage = null, plain = null, withFile = null;
        foreach (var x in ex.GetMethods())
        {
            if (!x.IsConstructor || x.Signature.IsStatic) continue;
            if (x.Signature.Length == 0) plain = x;
            else if (x.Signature.Length == 1 && x.Signature[0].IsString) withMessage = x;
            else if (x.Signature.Length == 2 && x.Signature[0].IsString && x.Signature[1].IsString) withFile = x;
        }
        // (a missing assembly: FileNotFoundException(message, fileName), its FileName the assembly's display name)
        if (e is TypeSystemException.FileNotFoundException f && message != null && withFile != null)
        {
            c.Emit(ILOpcode.ldstr, emit.NewToken(message));
            c.Emit(ILOpcode.ldstr, emit.NewToken(f.Arguments[0]));
            c.Emit(ILOpcode.newobj, emit.NewToken(withFile));
        }
        else if (message != null && withMessage != null)
        {
            c.Emit(ILOpcode.ldstr, emit.NewToken(message));
            c.Emit(ILOpcode.newobj, emit.NewToken(withMessage));
        }
        else c.Emit(ILOpcode.newobj, emit.NewToken(plain!));
        c.Emit(ILOpcode.throw_);
        return emit.Link(m);
    }
}
