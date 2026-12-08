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

    /// <summary>The import failed with an exception .NET throws at run time for the same IL (not a limit of this compiler:
    /// those are NotSupportedException, and stay compile errors).</summary>
    public static bool Applies(System.Exception e) => !Off && e is System.InvalidProgramException or System.BadImageFormatException or TypeSystemException;

    /// <summary>A type the imported body has a value or an object of whose layout .NET refuses (an explicit layout with an object
    /// field overlapped by a non-object field, a bad field offset): the exception, which .NET throws when it compiles the method,
    /// as NativeAOT's scanner does when it computes the layout; null when every layout loads. Locals, and the types of the nodes.</summary>
    public static TypeSystemException? BadLayout(Il2Native.IL.Ir.Body body)
    {
        if (Off) return null;
        foreach (var v in body.Vars) if (v.Type.IsValueType && Touch(v.Type) is { } e) return e;
        foreach (var b in body.Blocks)
        {
            // (a value of the type, or an object made of it: what needs its layout; a typeof or a cast does not)
            foreach (var n in b.Phis) if (n.Kind == Il2Native.IL.Ir.VK.Struct && n.Type != null && Touch(n.Type) is { } e) return e;
            foreach (var n in b.Code) if ((n.Kind == Il2Native.IL.Ir.VK.Struct || n.Op == Il2Native.IL.Ir.Opc.NewObj) && n.Type != null && Touch(n.Type) is { } e) return e;
        }
        return null;
    }

    static TypeSystemException? Touch(TypeDesc t)
    {
        if (t is not MetadataType dt || dt.IsInterface || dt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || dt.IsCanonicalSubtype(CanonicalFormKind.Any)) return null;
        try { _ = dt.IsValueType ? dt.InstanceFieldSize : dt.InstanceByteCountUnaligned; }
        catch (TypeSystemException e)
        {
            // (CoreCLR names the assembly by its display name in a layout failure's message)
            if (dt.Module is Internal.TypeSystem.Ecma.EcmaModule em) s_assemblyOf.AddOrUpdate(e, em.Assembly.GetName().ToAssemblyName().FullName);
            return e;
        }
        return null;
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeSystemException, string> s_assemblyOf = new();

    /// <summary>The display name of the loaded assembly of this simple name, as CoreCLR names it in a load failure's message
    /// ("System.Runtime, Version=11.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"); the name itself when none is.</summary>
    static string FullName(TypeSystemContext ctx, string simple)
    {
        try
        {
            if (simple.Contains(',')) return simple;
            if (ctx.ResolveAssembly(new System.Reflection.Metadata.AssemblyNameInfo(simple), throwIfNotFound: false) is Internal.TypeSystem.Ecma.EcmaModule em)
                return em.Assembly.GetName().ToAssemblyName().FullName;
        }
        catch (System.Exception) { }
        return simple;
    }

    /// <summary>The body: `newobj Exception(message); throw` of the exception .NET throws (InvalidProgramException's own
    /// message, as CoreCLR's; a load failure's message as the type system formats it, which follows CoreCLR's).</summary>
    public static MethodIL Body(MethodDesc m, System.Exception e)
    {
        var ctx = m.Context;
        var (ns, name, message) = e switch
        {
            // (CoreCLR's messages where the type system's arguments give them)
            TypeSystemException.TypeLoadException { StringID: ExceptionStringID.ClassLoadGeneral } tl => ("System", "TypeLoadException", $"Could not load type '{tl.TypeName}' from assembly '{FullName(ctx, tl.AssemblyName)}'."),
            TypeSystemException.TypeLoadException { StringID: ExceptionStringID.ClassLoadExplicitLayout } tl => ("System", "TypeLoadException", $"Could not load type '{tl.TypeName}' from assembly '{(s_assemblyOf.TryGetValue(tl, out var full) ? full : tl.AssemblyName)}' because it contains an object field at offset {(tl.Arguments.Count > 2 ? tl.Arguments[2] : "0")} that is incorrectly aligned or overlapped by a non-object field."),
            TypeSystemException.TypeLoadException => ("System", "TypeLoadException", e.Message),
            TypeSystemException.MissingMethodException => ("System", "MissingMethodException", e.Message),
            TypeSystemException.MissingFieldException mf when mf.Arguments.Count > 0 => ("System", "MissingFieldException", $"Field not found: '{mf.Arguments[0]}'."),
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
