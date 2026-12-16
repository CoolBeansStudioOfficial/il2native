#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Il2Native.IL.Ir;

/// <summary>The low stage's text form, for tests and dumps (IL2NATIVE_DUMP_LOW=name). One function:
/// <code>
/// func $name (i32 i64) -> (i32)
///   var i32
///   region r1 try in r0
///   region r2 catch of r1 tag $exc ref in r0
/// b0 in r0:
///   v0:i32 = arg 0
///   v2:i32 = const 5
///   v3:i32 = lo I32Add v0 v2
///   v4:i32 = lo I32Load v3 +8 align 2
///   lo I32Store v3 v4 +4 align 2
///   v5:i32 = call $f v4
///   v6:i32 = calli (i32) -> (i32) v4 v5
///   v7:i32 = varld 0
///   varst 0 v7
///   brif v7 b1 b2
/// b1 in r0 preds(b0):
///   v8:i32 = phi v7
///   ret v8
/// </code>
/// Constants with symbols: <c>const &amp;name+4</c> (an address), <c>const type#12</c>, <c>const fn $f</c> (a table index).
/// Other terminators: <c>br b1</c>, <c>switch v1 b1 b2 b3</c> (the last the default), <c>throw $exc v1</c>,
/// <c>rethrow v9</c>, <c>unreachable</c>; a catch's values: <c>v9:exn = catch -1</c>, <c>v10:i32 = catch 0</c>.</summary>
public static class LowText
{
    public static string KindName(VK k) => k switch
    {
        VK.I32 => "i32", VK.I64 => "i64", VK.F32 => "f32", VK.F64 => "f64", VK.V128 => "v128", VK.Exn => "exn", VK.Void => "void",
        _ => k.ToString().ToLowerInvariant(),
    };

    static VK ParseKind(string s) => s switch
    {
        "i32" => VK.I32, "i64" => VK.I64, "f32" => VK.F32, "f64" => VK.F64, "v128" => VK.V128, "exn" => VK.Exn, "void" => VK.Void,
        _ => throw new FormatException("a kind: " + s),
    };

    static string Sig(LowSig s) => "(" + string.Join(" ", s.Params.Select(KindName)) + ") -> (" + string.Join(" ", s.Results.Select(KindName)) + ")";

    public static string Print(LowFunction f)
    {
        var sb = new StringBuilder();
        sb.Append("func $").Append(f.Name).Append(' ').Append(Sig(f.Sig)).Append('\n');
        if (f.Body is not { } body) return sb.Append("  import ").Append(f.ImportModule).Append(' ').Append(f.ImportName).Append('\n').ToString();
        foreach (var v in body.Vars) sb.Append("  var ").Append(KindName(v.Kind)).Append('\n');
        var rid = new Dictionary<FRegion, int>();
        foreach (var r in body.Regions) rid[r] = rid.Count;
        foreach (var r in body.Regions)
        {
            if (r.Kind == RegionKind.Root) continue;
            sb.Append("  region r").Append(rid[r]).Append(' ');
            if (r.Kind == RegionKind.Try) sb.Append("try");
            else
            {
                sb.Append("catch of r").Append(rid[r.Try]);
                if (r.Tag != null) sb.Append(" tag $").Append(r.Tag.Name);
                if (r.CatchRef) sb.Append(" ref");
            }
            sb.Append(" in r").Append(rid[r.Parent]).Append('\n');
        }
        foreach (var b in body.Blocks)
        {
            sb.Append(b).Append(" in r").Append(rid[b.Region]);
            if (b.Preds.Count > 0) sb.Append(" preds(").Append(string.Join(",", b.Preds)).Append(')');
            sb.Append(":\n");
            foreach (var n in b.Phis) sb.Append("  ").Append(Node(n)).Append('\n');
            foreach (var n in b.Code) sb.Append("  ").Append(Node(n)).Append('\n');
        }
        return sb.ToString();
    }

    static string Num(FNode n) => n.Kind switch
    {
        VK.F32 => ((float)n.D).ToString("R", CultureInfo.InvariantCulture),
        VK.F64 => n.D.ToString("R", CultureInfo.InvariantCulture),
        _ => n.I.ToString(CultureInfo.InvariantCulture),
    };

    public static string Node(FNode n)
    {
        var sb = new StringBuilder();
        if (n.HasValue) sb.Append('v').Append(n.Id).Append(':').Append(KindName(n.Kind)).Append(" = ");
        string Ops() => string.Concat(n.A.Select(a => " v" + a.Id));
        switch (n.Op)
        {
            case Opc.Const:
                sb.Append("const ");
                if (n.X is IAddress a) sb.Append('&').Append(a.ToString()).Append(n.I >= 0 ? "+" : "").Append(n.I);
                else if (n.X is TypeIdRef t) sb.Append(t);
                else if (n.X is LowFunction g) sb.Append("fn $").Append(g.Name);
                else sb.Append(Num(n));
                break;
            case Opc.Arg: sb.Append("arg ").Append(n.I); break;
            case Opc.Phi: sb.Append("phi").Append(Ops()); break;
            case Opc.Select: sb.Append("select").Append(Ops()); break;
            case Opc.VarLd: sb.Append("varld ").Append(n.I); break;
            case Opc.VarSt: sb.Append("varst ").Append(n.I).Append(Ops()); break;
            case Opc.CatchVal: sb.Append("catch ").Append(n.I); break;
            case Opc.Call: sb.Append("call $").Append(((LowFunction)n.X!).Name).Append(Ops()); break;
            case Opc.CallI: sb.Append("calli ").Append(Sig((LowSig)n.X!)).Append(Ops()); break;
            case Opc.Lo:
                sb.Append("lo ").Append(n.L);
                if (n.X is LowGlobal gl) sb.Append(" $").Append(gl.Name);
                sb.Append(Ops());
                if (LOps.HasOffset(n.L)) sb.Append(" +").Append(n.I).Append(" align ").Append(n.Sub);
                if (n.L == LOp.F64x2ExtractLane) sb.Append(" lane ").Append(n.I);
                break;
            case Opc.Br: sb.Append("br ").Append(n.Block.Succs[0]); break;
            case Opc.BrIf: sb.Append("brif").Append(Ops()).Append(' ').Append(n.Block.Succs[0]).Append(' ').Append(n.Block.Succs[1]); break;
            case Opc.Switch: sb.Append("switch").Append(Ops()).Append(string.Concat(n.Block.Succs.Select(s => " " + s))); break;
            case Opc.Ret: sb.Append("ret").Append(Ops()); break;
            case Opc.Throw: sb.Append("throw $").Append(((LowTag)n.X!).Name).Append(Ops()); break;
            case Opc.Rethrow: sb.Append("rethrow").Append(Ops()); break;
            case Opc.Unreachable: sb.Append("unreachable"); break;
            default: sb.Append(FBody.Format(n)); break;
        }
        return sb.ToString();
    }

    /// <summary>A function from its text form. Calls, globals and exception kinds name the symbols' table (made on
    /// demand when not given: a function of the call's own signature, as the operands and the result say).</summary>
    public static LowFunction Parse(string text, LowModule? module = null, Func<string, IAddress>? address = null)
    {
        var lines = text.Replace("\r", "").Split('\n').Select(l => { int c = l.IndexOf(";;"); return (c >= 0 ? l[..c] : l).Trim(); }).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0 || !lines[0].StartsWith("func $")) throw new FormatException("a function starts with: func $name (params) -> (results)");
        var head = lines[0]["func $".Length..];
        int sp = head.IndexOf(' ');
        var name = head[..sp];
        var sig = ParseSig(head[(sp + 1)..].Trim(), out _);
        var f = new LowFunction(name, sig);
        var body = new FBody(f);
        f.Body = body;
        body.Root = body.NewRegion(RegionKind.Root);
        body.Regions.Add(body.Root);
        for (int i = 0; i < sig.Params.Length; i++) body.Args.Add(default);
        var regions = new List<FRegion> { body.Root };
        var blocks = new Dictionary<string, FBlock>();
        var values = new Dictionary<int, FNode>();
        var fixups = new List<(FNode n, List<int> ids)>();
        var succs = new List<(FBlock b, List<string> targets)>();
        var predNames = new Dictionary<FBlock, List<string>>();
        int maxId = -1;
        FBlock Blk(string s) { if (!blocks.TryGetValue(s, out var b)) blocks[s] = b = body.NewBlock(int.Parse(s[1..], CultureInfo.InvariantCulture), 0, default); return b; }
        LowFunction Fn(string s, FNode? call)
        {
            var hit = module?.Functions.FirstOrDefault(g => g.Name == s);
            if (hit != null) return hit;
            hit = new LowFunction(s, call is not { } c ? new LowSig([], []) : new LowSig(c.A.Select(a => a.Kind).ToArray(), c.Kind == VK.Void ? [] : [c.Kind]));
            module?.Functions.Add(hit);
            return hit;
        }
        LowGlobal Glob(string s, VK k)
        {
            var g = module?.Globals.FirstOrDefault(x => x.Name == s);
            if (g == null) { g = new LowGlobal(s, k, true, 0); module?.Globals.Add(g); }
            return g;
        }
        LowTag Tag(string s, VK[] carried)
        {
            var t = module?.Tags.FirstOrDefault(x => x.Name == s);
            if (t == null) { t = new LowTag(s, new LowSig(carried, [])); module?.Tags.Add(t); }
            return t;
        }
        var tagUses = new List<(FRegion r, string name)>();
        FBlock cur = default;
        for (int li = 1; li < lines.Count; li++)
        {
            var l = lines[li];
            if (l.StartsWith("var ")) { body.NewVar(ParseKind(l[4..].Trim())); continue; }
            if (l.StartsWith("import ")) { var p = l.Split(' '); f.ImportModule = p[1]; f.ImportName = p[2]; f.Body = null; return f; }
            if (l.StartsWith("region "))
            {
                var p = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var r = body.NewRegion(RegionKind.Root);
                int id = int.Parse(p[1][1..], CultureInfo.InvariantCulture);
                while (regions.Count <= id) regions.Add(default);
                regions[id] = r;
                int at = 2;
                if (p[at] == "try") { r.Kind = RegionKind.Try; at++; }
                else if (p[at] == "catch")
                {
                    r.Kind = RegionKind.Catch;
                    r.Try = regions[int.Parse(p[at + 2][1..], CultureInfo.InvariantCulture)];
                    r.Try.Handlers.Add(r);
                    at += 3;
                    if (p[at] == "tag") { tagUses.Add((r, p[at + 1][1..])); at += 2; }
                    if (p[at] == "ref") { r.CatchRef = true; at++; }
                }
                else throw new FormatException("a region: " + l);
                if (p[at] != "in") throw new FormatException("a region's parent: " + l);
                r.Parent = regions[int.Parse(p[at + 1][1..], CultureInfo.InvariantCulture)];
                r.Parent.Children.Add(r);
                body.Regions.Add(r);
                continue;
            }
            if (l.EndsWith(':') && l.StartsWith('b'))
            {
                var h = l[..^1];
                var parts = h.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                cur = Blk(parts[0]);
                body.Blocks.Add(cur);
                cur.Region = regions[int.Parse(parts[2][1..], CultureInfo.InvariantCulture)];
                cur.Region.Blocks.Add(cur);
                if (cur.Region.Kind != RegionKind.Root && cur.Region.Entry.IsNull) { var cr = cur.Region; cr.Entry = cur; }
                var pi = h.IndexOf("preds(");
                predNames[cur] = pi >= 0 ? h[(pi + 6)..h.IndexOf(')', pi)].Split(',', StringSplitOptions.RemoveEmptyEntries).ToList() : [];
                continue;
            }
            if (cur.IsNull) throw new FormatException("an operation outside a block: " + l);
            var n = body.NewNode(Opc.Unreachable, VK.Void, StackType.None);
            n.Block = cur;
            var rest = l;
            int eq = l.IndexOf(" = ");
            if (eq > 0 && l.StartsWith('v'))
            {
                var def = l[..eq];
                int colon = def.IndexOf(':');
                n.Id = int.Parse(def[1..colon], CultureInfo.InvariantCulture);
                n.Kind = ParseKind(def[(colon + 1)..]);
                rest = l[(eq + 3)..];
            }
            else n.Id = -1;
            var w = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var operands = new List<int>();
            void Operand(string s) => operands.Add(int.Parse(s[1..], CultureInfo.InvariantCulture));
            List<string> targets = [];
            switch (w[0])
            {
                case "const":
                    n.Op = Opc.Const;
                    if (w[1].StartsWith('&'))
                    {
                        var sym = w[1][1..];
                        int plus = sym.LastIndexOfAny(['+', '-']);
                        n.I = long.Parse(sym[plus..], CultureInfo.InvariantCulture);
                        n.X = address?.Invoke(sym[..plus]) ?? new FixedAddress(0);
                    }
                    else if (w[1].StartsWith("type#")) n.X = TypeIdRef.Of(int.Parse(w[1][5..], CultureInfo.InvariantCulture));
                    else if (w[1] == "fn") n.X = Fn(w[2][1..], null);
                    else if (n.Kind is VK.F32 or VK.F64) n.D = double.Parse(w[1], CultureInfo.InvariantCulture);
                    else n.I = long.Parse(w[1], CultureInfo.InvariantCulture);
                    break;
                case "arg": n.Op = Opc.Arg; n.I = long.Parse(w[1], CultureInfo.InvariantCulture); body.Args.Set((int)n.I, n); break;
                case "phi": n.Op = Opc.Phi; foreach (var s in w.Skip(1)) Operand(s); break;
                case "select": n.Op = Opc.Select; foreach (var s in w.Skip(1)) Operand(s); break;
                case "varld": n.Op = Opc.VarLd; n.I = long.Parse(w[1], CultureInfo.InvariantCulture); break;
                case "varst": n.Op = Opc.VarSt; n.I = long.Parse(w[1], CultureInfo.InvariantCulture); Operand(w[2]); break;
                case "catch": n.Op = Opc.CatchVal; n.I = long.Parse(w[1], CultureInfo.InvariantCulture); break;
                case "call": n.Op = Opc.Call; n.X = w[1][1..]; foreach (var s in w.Skip(2)) Operand(s); break;
                case "calli":
                {
                    n.Op = Opc.CallI;
                    var after = rest["calli ".Length..];
                    n.X = ParseSig(after, out int used);
                    foreach (var s in after[used..].Split(' ', StringSplitOptions.RemoveEmptyEntries)) Operand(s);
                    break;
                }
                case "lo":
                {
                    n.Op = Opc.Lo;
                    if (!LOps.TryParse(w[1], out var lop)) throw new FormatException("a low operation: " + w[1]);
                    n.L = lop;
                    int i = 2;
                    if (n.L is LOp.GlobalGet or LOp.GlobalSet) n.X = w[i++][1..];
                    n.Sub = (byte)(LOps.HasOffset(n.L) ? LOps.NaturalAlign(n.L) : 0);
                    for (; i < w.Length; i++)
                    {
                        if (w[i].StartsWith('v')) Operand(w[i]);
                        else if (w[i].StartsWith('+')) n.I = long.Parse(w[i][1..], CultureInfo.InvariantCulture);
                        else if (w[i] == "align") n.Sub = byte.Parse(w[++i], CultureInfo.InvariantCulture);
                        else if (w[i] == "lane") n.I = long.Parse(w[++i], CultureInfo.InvariantCulture);
                        else throw new FormatException("a low operation's word: " + w[i]);
                    }
                    break;
                }
                case "br": n.Op = Opc.Br; targets.Add(w[1]); break;
                case "brif": n.Op = Opc.BrIf; Operand(w[1]); targets.Add(w[2]); targets.Add(w[3]); break;
                case "switch": n.Op = Opc.Switch; Operand(w[1]); targets.AddRange(w.Skip(2)); break;
                case "ret": n.Op = Opc.Ret; foreach (var s in w.Skip(1)) Operand(s); break;
                case "throw": n.Op = Opc.Throw; n.X = w[1][1..]; foreach (var s in w.Skip(2)) Operand(s); break;
                case "rethrow": n.Op = Opc.Rethrow; Operand(w[1]); break;
                case "unreachable": n.Op = Opc.Unreachable; break;
                default: throw new FormatException("an operation: " + l);
            }
            fixups.Add((n, operands));
            if (n.Id >= 0) { if (!values.TryAdd(n.Id, n)) throw new FormatException("v" + n.Id + " defined twice"); maxId = Math.Max(maxId, n.Id); }
            if (n.Op == Opc.Phi) cur.Phis.Add(n); else if (n.Op != Opc.Arg) cur.Code.Add(n);
            if (targets.Count > 0) succs.Add((cur, targets));
        }
        foreach (var (n, ids) in fixups) n.SetArgs(ids.Select(id => values.TryGetValue(id, out var v) ? v : throw new FormatException("v" + id + " is not defined")).ToArray());
        int next = maxId + 1;
        foreach (var n in values.Values.ToList()) if (n.Id < 0) n.Id = next++;
        foreach (var b in body.Blocks) foreach (var n in b.Code) if (n.Id < 0) n.Id = next++;
        body.SetNextId(next);
        for (int i = 0; i < body.Args.Count; i++)
            if (body.Args[i].IsNull)
            {
                var a = body.NewNode(Opc.Arg, sig.Params[i], StackType.None);
                a.I = i; a.Id = next++; a.Block = body.Blocks.Count > 0 ? body.Blocks[0] : default;
                body.Args.Set(i, a);
            }
        body.SetNextId(next);
        foreach (var (b, ts) in succs) foreach (var t in ts) b.Succs.Add(Blk(t));
        foreach (var b in body.Blocks)
            foreach (var p in predNames[b]) b.Preds.Add(Blk(p));
        // (a block whose predecessors the text does not list: in the order the branches are met)
        foreach (var b in body.Blocks)
            if (predNames[b].Count == 0)
                foreach (var p in body.Blocks) foreach (var s in p.Succs) if (s == b) b.Preds.Add(p);
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op == Opc.Call && n.X is string cn) n.X = Fn(cn, n);
                if (n.Op == Opc.Lo && n.X is string gn) n.X = Glob(gn, n.L == LOp.GlobalGet ? n.Kind : n.A[0].Kind);
                if (n.Op == Opc.Throw && n.X is string tn) n.X = Tag(tn, n.A.Select(a => a.Kind).ToArray());
            }
        foreach (var (r, tn) in tagUses)
        {
            var carried = r.Entry.IsNull ? [] : r.Entry.Code.Where(n => n.Op == Opc.CatchVal && n.I >= 0).OrderBy(n => n.I).Select(n => n.Kind).ToArray();
            r.Tag = Tag(tn, carried);
        }
        return f;
    }

    static LowSig ParseSig(string s, out int used)
    {
        // (a b) -> (c)
        int close1 = s.IndexOf(')');
        var ps = s[1..close1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(ParseKind).ToArray();
        int open2 = s.IndexOf('(', close1);
        int close2 = s.IndexOf(')', open2);
        var rs = s[(open2 + 1)..close2].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(ParseKind).ToArray();
        used = close2 + 1;
        return new LowSig(ps, rs);
    }
}
