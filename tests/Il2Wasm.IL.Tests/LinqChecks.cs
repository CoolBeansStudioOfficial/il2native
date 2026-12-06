using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Il2Wasm.IL.Tests;

/// <summary>No new LINQ in the compiler's analysis (src/Il2Wasm/IL/Memory and src/Il2Wasm/IL/Ir): every call into
/// System.Linq.Enumerable from a type of the Il2Wasm.IL.Memory or Il2Wasm.IL.Ir namespaces (its lambdas and iterators
/// included) is counted in the built Il2Wasm.IL.dll, and the count may not pass Limit. The self-compile reaches each
/// Enumerable iterator's generic virtual overrides once per element type: a LINQ call on a new element type adds
/// hundreds to thousands of methods (b5's out-of-memory self-compile). Write loops; the older sites stay, and the limit
/// is lowered when they go. The count is of calls in the IL, so it sees what a grep of the sources would miss
/// (query syntax, a method group passed to Select) and is blind to comments.</summary>
static class LinqChecks
{
    /// <summary>The count after the no-LINQ rewrite: lower it when sites go, never raise it.</summary>
    const int Limit = 1029;

    public static void Run(Checks c)
    {
        c.Section("no new LINQ in the analysis (Memory, Ir)");
        var sites = Sites(typeof(Il2Wasm.IL.Memory.OwnerFacts).Assembly.Location);
        if (sites.Count > Limit)
            foreach (var g in sites.GroupBy(s => s).OrderBy(g => g.Key, StringComparer.Ordinal)) c.Info($"{g.Key} x{g.Count()}");
        c.True($"calls into System.Linq.Enumerable from Memory and Ir: {sites.Count}, at most {Limit}", sites.Count <= Limit);
    }

    /// <summary>"Type::Method -> Enumerable.Name" for every call, ldftn included, from a Memory or Ir type into Enumerable.</summary>
    static List<string> Sites(string dll)
    {
        using var pe = new PEReader(File.OpenRead(dll));
        var md = pe.GetMetadataReader();
        var r = new List<string>();
        foreach (var th in md.TypeDefinitions)
        {
            var t = md.GetTypeDefinition(th);
            var top = t;
            while (!top.GetDeclaringType().IsNil) top = md.GetTypeDefinition(top.GetDeclaringType());
            if (md.GetString(top.Namespace) is not ("Il2Wasm.IL.Memory" or "Il2Wasm.IL.Ir")) continue;
            foreach (var mh in t.GetMethods())
            {
                var m = md.GetMethodDefinition(mh);
                if (m.RelativeVirtualAddress == 0) continue;
                var il = pe.GetMethodBody(m.RelativeVirtualAddress).GetILReader();
                while (il.RemainingBytes > 0)
                {
                    int op = il.ReadByte();
                    if (op == 0xFE) op = 0xFE00 | il.ReadByte();
                    if (op is 0x28 or 0x6F or 0x73 or 0xFE06)   // call, callvirt, newobj, ldftn
                    {
                        if (Enumerable(md, MetadataTokens.EntityHandle(il.ReadInt32())) is { } name)
                            r.Add(md.GetString(md.GetTypeDefinition(th).Name) + "::" + md.GetString(m.Name) + " -> Enumerable." + name);
                    }
                    else Skip(op, ref il);
                }
            }
        }
        return r;
    }

    /// <summary>The method's name when it is System.Linq.Enumerable's, else null.</summary>
    static string? Enumerable(MetadataReader md, EntityHandle h)
    {
        if (h.Kind == HandleKind.MethodSpecification) h = md.GetMethodSpecification((MethodSpecificationHandle)h).Method;
        if (h.Kind != HandleKind.MemberReference) return null;
        var mr = md.GetMemberReference((MemberReferenceHandle)h);
        if (mr.Parent.Kind != HandleKind.TypeReference) return null;
        var tr = md.GetTypeReference((TypeReferenceHandle)mr.Parent);
        return md.GetString(tr.Namespace) == "System.Linq" && md.GetString(tr.Name) == "Enumerable" ? md.GetString(mr.Name) : null;
    }

    /// <summary>Past an instruction's operand (ECMA-335 III).</summary>
    static void Skip(int op, ref BlobReader r)
    {
        if (op == 0x45) { int k = r.ReadInt32(); r.Offset += 4 * k; return; }   // switch
        r.Offset += op switch
        {
            0x0E or 0x0F or 0x10 or 0x11 or 0x12 or 0x13 or 0x1F or 0xDE or (>= 0x2B and <= 0x37) or 0xFE12 or 0xFE19 => 1,
            0xFE09 or 0xFE0A or 0xFE0B or 0xFE0C or 0xFE0D or 0xFE0E => 2,
            0x20 or 0x22 or 0xDD or (>= 0x38 and <= 0x44) => 4,
            0x21 or 0x23 => 8,
            0x27 or 0x28 or 0x29 or 0x6F or 0x70 or 0x71 or 0x72 or 0x73 or 0x74 or 0x75 or 0x79 or 0x7B or 0x7C or 0x7D or 0x7E or 0x7F
                or 0x80 or 0x81 or 0x8C or 0x8D or 0x8F or 0xA3 or 0xA4 or 0xA5 or 0xC2 or 0xC6 or 0xD0 or 0xD1
                or 0xFE06 or 0xFE07 or 0xFE15 or 0xFE16 or 0xFE1C => 4,
            _ => 0,
        };
    }
}
