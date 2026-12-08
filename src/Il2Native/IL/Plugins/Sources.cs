#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Il2Native.IL.Ir;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Plugins;

/// <summary>Every IR operation back to IL and source (SPEC 11.1): its IL offset (Node.ILOffset), its method, the
/// sequence point at or before the offset in the portable PDB beside the assembly, the names of parameters (metadata)
/// and locals (the PDB's scopes), and an expression's text in C#'s terms.</summary>
sealed class Sources : IDisposable
{
    readonly Func<string, string?> _pathOf;
    readonly Dictionary<EcmaModule, MetadataReader?> _pdbs = new();
    readonly List<MetadataReaderProvider> _providers = [];
    readonly Dictionary<MethodDesc, SequencePoint[]> _points = new();

    public Sources(Func<string, string?> pathOf) { _pathOf = pathOf; }

    public void Dispose() { foreach (var p in _providers) p.Dispose(); }

    MetadataReader? Pdb(EcmaModule m)
    {
        if (_pdbs.TryGetValue(m, out var r)) return r;
        r = null;
        var name = m.MetadataReader.GetString(m.MetadataReader.GetAssemblyDefinition().Name);
        if (_pathOf(name) is { } path && File.Exists(Path.ChangeExtension(path, ".pdb")))
        {
            try
            {
                var p = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(Path.ChangeExtension(path, ".pdb")));
                _providers.Add(p);
                r = p.GetMetadataReader();
            }
            catch (BadImageFormatException) { }
        }
        _pdbs[m] = r;
        return r;
    }

    SequencePoint[] Points(MethodDesc m)
    {
        var t = m.GetTypicalMethodDefinition();
        if (_points.TryGetValue(t, out var sp)) return sp;
        sp = [];
        if (t is EcmaMethod em && Pdb(em.Module) is { } pdb)
        {
            try { sp = pdb.GetMethodDebugInformation(em.Handle.ToDebugInformationHandle()).GetSequencePoints().ToArray(); }
            catch (BadImageFormatException) { }
        }
        return _points[t] = sp;
    }

    public SourcePosition? Position(MethodDesc m, int ilOffset)
    {
        if (ilOffset < 0) return null;
        var pts = Points(m);
        SequencePoint? best = null;
        foreach (var p in pts) if (p.Offset <= ilOffset && (best == null || p.Offset >= best.Value.Offset) && !p.IsHidden) best = p;
        if (best is not { } s) return null;
        var em = (EcmaMethod)m.GetTypicalMethodDefinition();
        var pdb = Pdb(em.Module)!;
        return new SourcePosition(pdb.GetString(pdb.GetDocument(s.Document).Name), s.StartLine, s.StartColumn, s.EndLine, s.EndColumn);
    }

    public string? LocalName(MethodDesc m, int local, int ilOffset = -1)
    {
        if (m.GetTypicalMethodDefinition() is not EcmaMethod em || Pdb(em.Module) is not { } pdb) return null;
        try
        {
            foreach (var sh in pdb.GetLocalScopes(em.Handle))
            {
                var scope = pdb.GetLocalScope(sh);
                if (ilOffset >= 0 && (ilOffset < scope.StartOffset || ilOffset >= scope.EndOffset)) continue;
                foreach (var vh in scope.GetLocalVariables())
                {
                    var v = pdb.GetLocalVariable(vh);
                    if (v.Index == local && (v.Attributes & LocalVariableAttributes.DebuggerHidden) == 0) return pdb.GetString(v.Name);
                }
            }
        }
        catch (BadImageFormatException) { }
        return null;
    }

    public static string ParameterName(MethodDesc m, int arg)
    {
        bool hasThis = !m.Signature.IsStatic;
        if (hasThis && arg == 0) return "this";
        int i = arg - (hasThis ? 1 : 0);
        if (m.GetTypicalMethodDefinition() is EcmaMethod em)
        {
            var md = em.MetadataReader;
            foreach (var ph in md.GetMethodDefinition(em.Handle).GetParameters())
            {
                var p = md.GetParameter(ph);
                if (p.SequenceNumber == i + 1) return md.GetString(p.Name);
            }
        }
        return "arg" + i;
    }

    /// <summary>The IL local an SSA value is stored into right where it is computed (the instruction after its own is a
    /// stloc), as the PDB names it: the developer's name for the value.</summary>
    public string? StoredLocalName(MethodDesc m, Node n)
    {
        if (n.ILOffset < 0 || n.Block?.Code == null) return null;
        MethodIL? il;
        try { il = m.GetTypicalMethodDefinition() is EcmaMethod em ? EcmaMethodIL.Create(em) : null; }
        catch { return null; }
        if (il == null) return null;
        var code = il.GetILBytes();
        var rd = new ILReader(code, n.ILOffset);
        if (!rd.HasNext) return null;
        var op = rd.ReadILOpcode();
        rd.Skip(op);
        if (!rd.HasNext) return null;
        int at = rd.Offset;
        var next = rd.ReadILOpcode();
        int local = next switch
        {
            ILOpcode.stloc_0 => 0, ILOpcode.stloc_1 => 1, ILOpcode.stloc_2 => 2, ILOpcode.stloc_3 => 3,
            ILOpcode.stloc_s => rd.ReadILByte(), ILOpcode.stloc => rd.ReadILUInt16(),
            _ => -1,
        };
        return local < 0 ? null : LocalName(m, local, at);
    }
}

/// <summary>An IR expression as C#-like text over the program's names: parameters by name, fields as members of their
/// receiver, getter calls as properties, constants, arithmetic and comparisons with C#'s operators. A value stored in a
/// named local where it is computed is that local's name. <c>rename</c> may give any node's text first.</summary>
sealed class ExpressionWriter(Sources sources, MethodDesc method, Func<Node, string?>? rename, bool localNames = false)
{
    readonly HashSet<Node> _open = [];

    public string Write(Node n, bool top = true)
    {
        if (rename?.Invoke(n) is { } r) return r;
        if ((!top || localNames) && n.Op is not (Opc.Arg or Opc.Const or Opc.LdNull or Opc.LdStr) && sources.StoredLocalName(method, n) is { } local) return local;
        if (!_open.Add(n)) return "v" + n.Id;
        try { return Core(n); }
        finally { _open.Remove(n); }
    }

    string W(Node n) => Write(n, false);
    string P(Node n) { var s = W(n); return Atomic(n, s) ? s : "(" + s + ")"; }
    static bool Atomic(Node n, string s) => n.Op is Opc.Arg or Opc.Const or Opc.LdNull or Opc.LdStr or Opc.LdFld or Opc.LdSFld or Opc.Call or Opc.VarLd or Opc.LdElem || s.All(c => char.IsLetterOrDigit(c) || c is '_' or '.');

    string Core(Node n)
    {
        switch (n.Op)
        {
            case Opc.Arg: return Sources.ParameterName(method, (int)n.I);
            case Opc.Const:
                if (n.Kind is VK.F32 or VK.F64) return n.D.ToString("R", CultureInfo.InvariantCulture) + (n.Kind == VK.F32 ? "f" : "");
                if (n.Type is { } t && t.IsWellKnownType(WellKnownType.Boolean)) return n.I != 0 ? "true" : "false";
                return n.I.ToString(CultureInfo.InvariantCulture) + (n.Kind == VK.I64 ? "L" : "");
            case Opc.LdNull: return "null";
            case Opc.LdStr: return "\"" + ((string)n.X!).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            case Opc.LdFld:
                // (a member of `this`, as the source writes it: unqualified, unless the caller names `this`)
                if (n.A[0].Op == Opc.Arg && n.A[0].I == 0 && !method.Signature.IsStatic && rename?.Invoke(n.A[0]) == null) return MemberName((FieldDesc)n.X!);
                return P(n.A[0]) + "." + MemberName((FieldDesc)n.X!);
            case Opc.LdSFld: return TypeName(((FieldDesc)n.X!).OwningType) + "." + MemberName((FieldDesc)n.X!);
            case Opc.LdElem: return P(n.A[0]) + "[" + W(n.A[1]) + "]";
            case Opc.LdLen: return P(n.A[0]) + ".Length";
            case Opc.VarLd: return VarName(n);
            case Opc.LocA: return "ref " + VarName(n);
            case Opc.LdFldA: return "ref " + P(n.A[0]) + "." + MemberName((FieldDesc)n.X!);
            case Opc.LdSFldA: return "ref " + TypeName(((FieldDesc)n.X!).OwningType) + "." + MemberName((FieldDesc)n.X!);
            case Opc.LdInd or Opc.LdObj: return n.A[0].Op is Opc.LdFldA or Opc.LdSFldA or Opc.LocA ? W(n.A[0])[4..] : "*" + P(n.A[0]);
            case Opc.Bin:
            {
                var op = (BinOp)n.Sub switch
                {
                    BinOp.Add => "+", BinOp.Sub => "-", BinOp.Mul => "*", BinOp.Div or BinOp.DivUn => "/", BinOp.Rem or BinOp.RemUn => "%",
                    BinOp.And => "&", BinOp.Or => "|", BinOp.Xor => "^", BinOp.Shl => "<<", BinOp.Shr => ">>", _ => ">>>",
                };
                return P(n.A[0]) + " " + op + " " + P(n.A[1]);
            }
            case Opc.Un: return ((UnOp)n.Sub == UnOp.Neg ? "-" : "~") + P(n.A[0]);
            case Opc.Cmp: return CmpText(n, (CmpOp)n.Sub, false);
            case Opc.Conv: return W(n.A[0]);
            case Opc.Call or Opc.NewObj:
            {
                var m = (MethodDesc)n.X!;
                var name = m.GetName();
                bool inst = !m.Signature.IsStatic;
                var args = n.A.Skip(inst && n.Op == Opc.Call ? 1 : 0).Select(a => W(a)).ToList();
                string recv = n.Op == Opc.NewObj ? "new " + TypeName(m.OwningType) : inst ? P(n.A[0]) : TypeName(m.OwningType);
                if (n.Op == Opc.NewObj) return recv + "(" + string.Join(", ", args) + ")";
                if (name.StartsWith("get_") && args.Count == 0) return recv + "." + name[4..];
                if (name == "get_Item") return recv + "[" + string.Join(", ", args) + "]";
                if (name.StartsWith("op_") && args.Count == 2) return P(n.A[0]) + " " + Operator(name) + " " + P(n.A[1]);
                return recv + "." + name + "(" + string.Join(", ", args) + ")";
            }
            case Opc.IsInst: return P(n.A[0]) + " as " + TypeName((TypeDesc)n.X!);
            case Opc.CastClass: return "(" + TypeName((TypeDesc)n.X!) + ")" + P(n.A[0]);
            case Opc.Box: return W(n.A[0]);
            case Opc.UnboxAny: return "(" + TypeName((TypeDesc)n.X!) + ")" + P(n.A[0]);
            case Opc.Phi: return "v" + n.Id;
            default: return n.Op + "(" + string.Join(", ", n.A.Select(a => W(a))) + ")";
        }
    }

    static CmpOp Inverse(CmpOp c) => c switch
    {
        CmpOp.Eq => CmpOp.Ne, CmpOp.Ne => CmpOp.Eq, CmpOp.Gt => CmpOp.Le, CmpOp.Le => CmpOp.Gt, CmpOp.Ge => CmpOp.Lt, CmpOp.Lt => CmpOp.Ge,
        CmpOp.GtUn => CmpOp.LeUn, CmpOp.LeUn => CmpOp.GtUn, CmpOp.GeUn => CmpOp.LtUn, _ => CmpOp.GeUn,
    };

    static bool IsZero(Node x) => x.Op == Opc.Const && x.I == 0 && x.Kind is VK.I32;

    /// <summary>A comparison as C# writes it, or its negation (negate): `!(!x)` is x, the negation of an integer comparison is the
    /// inverse comparison, unsigned `> 0` is `!= 0` (a Debug build materializes a condition as 0 or 1 and tests that, which a plugin
    /// reads as the same condition a Release build branches on).</summary>
    string CmpText(Node n, CmpOp c, bool negate)
    {
        bool isFloat = n.A[0].Kind is VK.F32 or VK.F64;
        if (negate)
        {
            if (isFloat) return "!(" + CmpText(n, c, false) + ")";
            c = Inverse(c);
        }
        // (unsigned against zero: > is !=, <= is ==)
        if (n.A[0].Kind is VK.I32 or VK.I64 && IsZero(n.A[1]))
        {
            if (c == CmpOp.GtUn) c = CmpOp.Ne;
            else if (c == CmpOp.LeUn) c = CmpOp.Eq;
        }
        // (a test against zero or null: as C# writes it)
        if (n.A[1].Op == Opc.LdNull || IsZero(n.A[1]) && IsBool(n.A[0]))
        {
            if (c == CmpOp.Eq && n.A[1].Op == Opc.Const) return NegatedCondition(n.A[0]);
            if (c is CmpOp.Ne or CmpOp.GtUn && n.A[1].Op == Opc.Const) return W(n.A[0]);
        }
        var op = c switch
        {
            CmpOp.Eq => "==", CmpOp.Ne => "!=", CmpOp.Gt or CmpOp.GtUn => ">", CmpOp.Ge or CmpOp.GeUn => ">=",
            CmpOp.Lt or CmpOp.LtUn => "<", _ => "<=",
        };
        bool un = c is CmpOp.GtUn or CmpOp.GeUn or CmpOp.LtUn or CmpOp.LeUn && n.A[0].Kind != VK.Ref;
        string L(Node x) => un ? "(" + (x.Kind == VK.I64 ? "ulong" : "uint") + ")" + P(x) : P(x);
        return L(n.A[0]) + " " + op + " " + L(n.A[1]);
    }

    /// <summary>The negation of a condition node: of a comparison, its inverse (a negated test is its operand again); else `!x`.</summary>
    string NegatedCondition(Node x)
    {
        if (x.Op == Opc.Cmp)
        {
            var c = (CmpOp)x.Sub;
            // (the negation of a negation: the value tested)
            if (c == CmpOp.Eq && IsZero(x.A[1]) && IsBool(x.A[0])) return W(x.A[0]);
            return CmpText(x, c, true);
        }
        return "!" + P(x);
    }

    static bool IsBool(Node n) => n.Type is { } t && t.IsWellKnownType(WellKnownType.Boolean) || n.Op == Opc.Cmp;

    static string Operator(string name) => name switch
    {
        "op_Equality" => "==", "op_Inequality" => "!=", "op_Addition" => "+", "op_Subtraction" => "-", "op_Multiply" => "*",
        "op_Division" => "/", "op_LessThan" => "<", "op_GreaterThan" => ">", "op_LessThanOrEqual" => "<=", "op_GreaterThanOrEqual" => ">=",
        _ => name,
    };

    string VarName(Node n)
    {
        // (a variable is an IL local or argument: its index among the body's variables does not name it; the IL that
        // loads it does)
        if (n.ILOffset >= 0 && method.GetTypicalMethodDefinition() is EcmaMethod em)
        {
            try
            {
                var code = EcmaMethodIL.Create(em).GetILBytes();
                var rd = new ILReader(code, n.ILOffset);
                var op = rd.ReadILOpcode();
                int local = op switch
                {
                    ILOpcode.ldloc_0 => 0, ILOpcode.ldloc_1 => 1, ILOpcode.ldloc_2 => 2, ILOpcode.ldloc_3 => 3,
                    ILOpcode.ldloc_s or ILOpcode.ldloca_s => rd.ReadILByte(), ILOpcode.ldloc or ILOpcode.ldloca => rd.ReadILUInt16(),
                    _ => -1,
                };
                if (local >= 0 && sources.LocalName(method, local, n.ILOffset) is { } name) return name;
                int arg = op switch
                {
                    ILOpcode.ldarg_0 => 0, ILOpcode.ldarg_1 => 1, ILOpcode.ldarg_2 => 2, ILOpcode.ldarg_3 => 3,
                    ILOpcode.ldarg_s or ILOpcode.ldarga_s => rd.ReadILByte(), ILOpcode.ldarg or ILOpcode.ldarga => rd.ReadILUInt16(),
                    _ => -1,
                };
                if (arg >= 0) return Sources.ParameterName(method, arg);
            }
            catch { }
        }
        return "var" + n.I;
    }

    public static string MemberName(FieldDesc f)
    {
        var n = f.GetName();
        // (an auto-property's backing field: the property)
        return n.StartsWith('<') && n.EndsWith(">k__BackingField") ? n[1..n.IndexOf('>')] : n;
    }

    public static string TypeName(TypeDesc t) => Keyword(t) ?? (t is MetadataType mt
        ? (mt.ContainingType != null ? TypeName(mt.ContainingType) + "." : mt.GetNamespace().Length > 0 ? mt.GetNamespace() + "." : "") + StripArity(mt.GetName())
            + (t.HasInstantiation ? "<" + string.Join(", ", Enumerable.Range(0, t.Instantiation.Length).Select(i => TypeName(t.Instantiation[i]))) + ">" : "")
        : t switch
        {
            ArrayType at => TypeName(at.ElementType) + "[" + new string(',', at.Rank - 1) + "]",
            ByRefType br => "ref " + TypeName(br.ParameterType),
            PointerType p => TypeName(p.ParameterType) + "*",
            _ => t.ToString()!,
        });

    static string? Keyword(TypeDesc t) => t.Category switch
    {
        TypeFlags.Boolean => "bool", TypeFlags.Char => "char", TypeFlags.SByte => "sbyte", TypeFlags.Byte => "byte", TypeFlags.Int16 => "short",
        TypeFlags.UInt16 => "ushort", TypeFlags.Int32 => "int", TypeFlags.UInt32 => "uint", TypeFlags.Int64 => "long", TypeFlags.UInt64 => "ulong",
        TypeFlags.Single => "float", TypeFlags.Double => "double", TypeFlags.Void => "void",
        _ => t.IsString ? "string" : t.IsObject ? "object" : null,
    };

    static string StripArity(string n) => n.IndexOf('`') is int i and >= 0 ? n[..i] : n;
}
