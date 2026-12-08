#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Reach;

/// <summary>The trimming analysis' warnings at the uses of members annotated as unsafe for it (SPEC 4.3), as ILLink and
/// NativeAOT give them, with their ids, so that a project that suppresses one for NativeAOT suppresses it here:
/// <list type="bullet">
/// <item>IL2026: a use of a member marked [RequiresUnreferencedCode] (it reaches what the analysis cannot follow);</item>
/// <item>IL3050: a use of a member marked [RequiresDynamicCode] (it generates code at run time, which an ahead-of-time
/// compiled module cannot run);</item>
/// <item>IL3002: a use of a member marked [RequiresAssemblyFiles] (it reads the assemblies as files, which a module has
/// none of).</item>
/// </list>
/// A use is a call, a constructor call, a method's address taken (ldftn, ldvirtftn) or, for an attribute on a type, a
/// use of its static members and constructors (ILLink's rule: the attribute on a type covers those, not its instance
/// methods). The uses are those in the methods the whole-program fixed point found live, of the program's and its
/// packages' assemblies (the framework's own code is annotated and checked upstream).
/// <para>As ILLink does, there is no warning where the using method is itself marked with the same attribute (on it or on a
/// type around it), and none where [UnconditionalSuppressMessage] with the id is on it, on a type around it, or on the
/// module with Scope = "module". Compiler-generated code (lambdas, local functions, iterators and async state machines)
/// answers as the user method it was generated from.</para>
/// IL2NATIVE_NO_REQUIRES_WARNINGS=1: none of these warnings.</summary>
public static class RequiresWarnings
{
    public static bool Off => Environment.GetEnvironmentVariable("IL2NATIVE_NO_REQUIRES_WARNINGS") == "1";

    public sealed record Finding(MethodDesc Caller, int ILOffset, string Id, string Message);

    const string Ns = "System.Diagnostics.CodeAnalysis";
    static readonly (string Attr, string Id, string When)[] s_kinds =
    [
        ("RequiresUnreferencedCodeAttribute", "IL2026", "when trimming application code"),
        ("RequiresDynamicCodeAttribute", "IL3050", "when AOT compiling"),
        ("RequiresAssemblyFilesAttribute", "IL3002", "when embedded in a single-file app"),
    ];

    /// <summary>The warnings of the live methods whose module <paramref name="analyzed"/> says to check, in a stable
    /// order (the methods by name, then IL offset).</summary>
    public static List<Finding> Find(IEnumerable<MethodDesc> live, Func<EcmaModule, bool> analyzed)
    {
        var r = new List<Finding>();
        if (Off) return r;
        var callers = new SortedDictionary<string, EcmaMethod>(StringComparer.Ordinal);
        foreach (var m in live)
            if (m.GetTypicalMethodDefinition() is EcmaMethod em && analyzed(em.Module))
                callers.TryAdd(em.Module.Assembly.GetName().Name + "|" + MetadataTokens.GetToken(em.Handle).ToString("X8"), em);
        var seen = new HashSet<(MethodDesc, int, string)>();
        foreach (var caller in callers.Values)
        {
            var il = EcmaMethodIL.Create(caller);
            if (il == null) continue;
            var code = il.GetILBytes();
            var rd = new ILReader(code);
            while (rd.HasNext)
            {
                int at = rd.Offset;
                var op = rd.ReadILOpcode();
                switch (op)
                {
                    case ILOpcode.call or ILOpcode.callvirt or ILOpcode.newobj or ILOpcode.ldftn or ILOpcode.ldvirtftn:
                    {
                        if (Resolve(il, rd.ReadILToken()) is not MethodDesc target) break;
                        var t = target.GetTypicalMethodDefinition();
                        foreach (var (attr, id, when) in s_kinds)
                        {
                            var on = AttributeOn(t, attr);
                            if (on == null || Suppressed(caller, attr, id) || !seen.Add((caller, at, id))) continue;
                            r.Add(new Finding(caller, at, id, Message(Display(t), attr, when, on.Value)));
                        }
                        break;
                    }
                    case ILOpcode.ldsfld or ILOpcode.stsfld or ILOpcode.ldsflda:
                    {
                        if (Resolve(il, rd.ReadILToken()) is not FieldDesc f || f.OwningType.GetTypeDefinition() is not EcmaType ft) break;
                        foreach (var (attr, id, when) in s_kinds)
                        {
                            var on = Attribute(ft, attr);
                            // (a type's own static constructor and members use its statics: they are inside the attribute's scope)
                            if (on == null || Suppressed(caller, attr, id) || !seen.Add((caller, at, id))) continue;
                            r.Add(new Finding(caller, at, id, Message(Display(ft) + "." + f.GetName(), attr, when, on.Value)));
                        }
                        break;
                    }
                    default: rd.Skip(op); break;
                }
            }
        }
        return r;
    }

    // (through the method's IL, which also knows its synthetic tokens: a synchronized method's IL calls the lock's Enter and Exit
    // by tokens no module has, EcmaMethodIL.SyntheticToken)
    static object? Resolve(MethodIL il, int token)
    {
        try { return il.GetObject(token, NotFoundBehavior.ReturnNull); }
        catch (TypeSystemException) { return null; }
        catch (BadImageFormatException) { return null; }
    }

    /// <summary>The attribute a use of the method answers to: the method's own; for a static method or a constructor (not a
    /// static constructor), its type's.</summary>
    static (string Message, string? Url)? AttributeOn(MethodDesc m, string attr)
    {
        if (m is not EcmaMethod em) return null;
        if (Attribute(em.Module, em.MetadataReader.GetMethodDefinition(em.Handle).GetCustomAttributes(), attr) is { } own) return own;
        if (((em.Attributes & System.Reflection.MethodAttributes.Static) != 0 || m.IsConstructor) && !m.IsStaticConstructor && m.OwningType is EcmaType et) return Attribute(et, attr);
        return null;
    }

    static (string Message, string? Url)? Attribute(EcmaType t, string attr) => Attribute(t.Module, t.MetadataReader.GetTypeDefinition(t.Handle).GetCustomAttributes(), attr);

    static (string Message, string? Url)? Attribute(EcmaModule module, CustomAttributeHandleCollection attrs, string attr)
    {
        var md = module.MetadataReader;
        foreach (var h in attrs)
        {
            var ca = md.GetCustomAttribute(h);
            if (!Is(md, ca, Ns, attr)) continue;
            string message = "", url = "";
            try
            {
                var v = ca.DecodeValue(new CustomAttributeTypeProvider(module));
                if (v.FixedArguments.Length > 0 && v.FixedArguments[0].Value is string s) message = s;
                foreach (var n in v.NamedArguments) if (n.Name == "Url" && n.Value is string u) url = u;
            }
            catch (BadImageFormatException) { }
            return (message, url.Length > 0 ? url : null);
        }
        return null;
    }

    /// <summary>Whether a custom attribute's type is Namespace.Name (by its constructor's parent, without resolving it).</summary>
    static bool Is(MetadataReader md, CustomAttribute ca, string ns, string name)
    {
        EntityHandle type;
        if (ca.Constructor.Kind == HandleKind.MemberReference) type = md.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent;
        else if (ca.Constructor.Kind == HandleKind.MethodDefinition) type = md.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType();
        else return false;
        if (type.Kind == HandleKind.TypeReference) { var tr = md.GetTypeReference((TypeReferenceHandle)type); return md.StringComparer.Equals(tr.Name, name) && md.StringComparer.Equals(tr.Namespace, ns); }
        if (type.Kind == HandleKind.TypeDefinition) { var td = md.GetTypeDefinition((TypeDefinitionHandle)type); return md.StringComparer.Equals(td.Name, name) && md.StringComparer.Equals(td.Namespace, ns); }
        return false;
    }

    /// <summary>ILLink's message (its resource texts for these ids).</summary>
    static string Message(string member, string attr, string when, (string Message, string? Url) a)
    {
        var sb = new StringBuilder($"Using member '{member}' which has '{attr}' can break functionality {when}.");
        if (a.Message.Length > 0) sb.Append(' ').Append(a.Message).Append(a.Message.EndsWith('.') ? "" : ".");
        if (a.Url != null) sb.Append(' ').Append(a.Url);
        return sb.ToString();
    }

    // ------------------------------------------------------------------ the using side

    static bool Suppressed(EcmaMethod caller, string attr, string id)
    {
        foreach (var m in Scopes(caller))
        {
            if (Attribute(m.Module, m.MetadataReader.GetMethodDefinition(m.Handle).GetCustomAttributes(), attr) != null) return true;
            if (Suppresses(m.Module, m.MetadataReader.GetMethodDefinition(m.Handle).GetCustomAttributes(), id, false)) return true;
            for (var t = m.OwningType as EcmaType; t != null; t = t.ContainingType as EcmaType)
            {
                if (Attribute(t, attr) != null) return true;
                if (Suppresses(t.Module, t.MetadataReader.GetTypeDefinition(t.Handle).GetCustomAttributes(), id, false)) return true;
            }
        }
        var md = caller.MetadataReader;
        return Suppresses(caller.Module, md.GetModuleDefinition().GetCustomAttributes(), id, true)
            || Suppresses(caller.Module, md.GetAssemblyDefinition().GetCustomAttributes(), id, true);
    }

    /// <summary>The method and, for compiler-generated code, the user methods it was generated from (a lambda's, a local
    /// function's, an iterator's or an async method's state machine: "&lt;Name&gt;..." in its own or its type's name).</summary>
    static IEnumerable<EcmaMethod> Scopes(EcmaMethod m)
    {
        yield return m;
        string? user = null;
        var name = m.GetName();
        if (name.StartsWith('<') && name.IndexOf('>') is > 1 and var e) user = name[1..e];
        var t = m.OwningType as EcmaType;
        for (var x = t; user == null && x != null && x.GetName().StartsWith('<'); x = x.ContainingType as EcmaType)
            if (x.GetName().IndexOf('>') is > 1 and var e2) user = x.GetName()[1..e2];
        if (user == null) yield break;
        // (the first type around it that is the user's)
        while (t != null && t.GetName().StartsWith('<')) t = t.ContainingType as EcmaType;
        if (t == null) yield break;
        foreach (var um in t.GetMethods())
            if (um is EcmaMethod uem && um.GetName() == user && uem != m) yield return uem;
    }

    /// <summary>[UnconditionalSuppressMessage(category, "IL2026[:...]")] among the attributes; on a module or assembly only
    /// with Scope = "module".</summary>
    static bool Suppresses(EcmaModule module, CustomAttributeHandleCollection attrs, string id, bool moduleLevel)
    {
        var md = module.MetadataReader;
        foreach (var h in attrs)
        {
            var ca = md.GetCustomAttribute(h);
            if (!Is(md, ca, Ns, "UnconditionalSuppressMessageAttribute")) continue;
            try
            {
                var v = ca.DecodeValue(new CustomAttributeTypeProvider(module));
                if (v.FixedArguments.Length < 2 || v.FixedArguments[1].Value is not string check) continue;
                int colon = check.IndexOf(':');
                if ((colon < 0 ? check : check[..colon]).Trim() != id) continue;
                if (moduleLevel)
                {
                    string? scope = null, target = null;
                    foreach (var n in v.NamedArguments) { if (n.Name == "Scope") scope = n.Value as string; else if (n.Name == "Target") target = n.Value as string; }
                    if (!string.Equals(scope, "module", StringComparison.OrdinalIgnoreCase) || target != null) continue;
                }
                return true;
            }
            catch (BadImageFormatException) { }
        }
        return false;
    }

    // ------------------------------------------------------------------ names as ILLink shows them

    static string Display(MethodDesc m)
    {
        var sb = new StringBuilder(Display(m.OwningType)).Append('.');
        sb.Append(m.IsConstructor || m.IsStaticConstructor ? ShortName(m.OwningType) : m.GetName());
        if (m.HasInstantiation) sb.Append('<').Append(Names(m.Instantiation)).Append('>');
        sb.Append('(');
        for (int i = 0; i < m.Signature.Length; i++) { if (i > 0) sb.Append(", "); sb.Append(ShortName(m.Signature[i])); }
        return sb.Append(')').ToString();
    }

    static string Display(TypeDesc t)
    {
        if (t is MetadataType mt)
        {
            var name = StripArity(mt.GetName());
            if (mt.HasInstantiation) name += "<" + Names(mt.Instantiation) + ">";
            if (mt.ContainingType != null) return Display(mt.ContainingType) + "." + name;
            var ns = mt.GetNamespace();
            return ns.Length > 0 ? ns + "." + name : name;
        }
        return t.ToString() ?? "";
    }

    static string ShortName(TypeDesc t) => t switch
    {
        ByRefType br => ShortName(br.ParameterType) + "&",
        PointerType p => ShortName(p.ParameterType) + "*",
        ArrayType a => ShortName(a.ElementType) + "[" + new string(',', a.Rank - 1) + "]",
        MetadataType mt => StripArity(mt.GetName()) + (mt.HasInstantiation ? "<" + Names(mt.Instantiation) + ">" : ""),
        _ => t.ToString() ?? "",
    };

    static string Names(Instantiation inst) { var l = new List<string>(); foreach (var t in inst) l.Add(ShortName(t)); return string.Join(", ", l); }

    static string StripArity(string n) => n.IndexOf('`') is > 0 and var i ? n[..i] : n;
}
