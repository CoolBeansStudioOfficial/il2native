#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Internal.TypeSystem;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Cache;

// Like Symbols.cs, part of the parallel lowering.

/// <summary>A method's requests in order, for the lowering cache (replayed on a hit) and for parallel lowering (applied at
/// the wave's end in queue order). The contract piece 5's waves rely on:
/// <list type="bullet">
/// <item>buffer false: every request goes to <c>inner</c> at once and is also recorded (the cache's log).</item>
/// <item>buffer true: nothing reaches <c>inner</c> but <see cref="At"/>, <see cref="Data"/> (a read of data made before
/// the waves: inner must answer it from any thread) and nothing else. A function request returns a stand-in
/// LowFunction per request; a type id a stand-in id (a TypeIdRef of a negative number, emitted with
/// LowBuilder.Tid); a table slot a negative slot (emitted with LowBuilder.I32Fn: the Instr's Ref is the function); a position
/// a number below -1 (Instr.Pos: -1 is "none"); an inline scope a negative number (Instr.Inl: 0 is "none"); an address
/// a stand-in IAddress whose Address throws; a global a stand-in LowGlobal; OwnFunction a new function of its own
/// (lowering fills it; Patch moves its content into the one the target makes).</item>
/// <item><see cref="ApplyTo"/>: replays every request and note to the target in the order they were made, exactly the
/// calls the serial loop would have made at that point (nothing is merged: whether the target makes a symbol once or
/// on every call stays the target's), each argument that is a stand-in replaced by its answer. Each answer is kept.</item>
/// <item><see cref="Patch"/>: rewrites the function the method's lowering filled, and its OwnFunctions: each Instr.Ref
/// stand-in to the real object, a stand-in TypeIdRef (and its i32.const immediate) to the real id, a stand-in table
/// slot immediate, Instr.Pos and Instr.Inl stand-ins.</item>
/// <item>Patch throws on a stand-in it has no answer for (another log's, or before ApplyTo), and on a negative TypeIdRef,
/// table-slot immediate, Pos below -1 or Inl below 0 that is no stand-in of this log: a missed route is a failed
/// compile, never a wrong module.</item>
/// </list>
/// One log serves one method's lowering on one thread; ApplyTo and Patch run on the driver's thread. Nothing in it is
/// static but TypeIdRef.Of (a concurrent table).</summary>
internal sealed class SymbolLog(ISymbols inner, bool buffer) : ISymbols, Il2Native.IL.Ir.LowModule.IWaveRoute
{
    enum R : byte
    {
        Function, Variant, Dispatch, GuardFallback, Generated, OwnFunction, TypeId, Constructed, Literal, StaticAddress,
        Global, TableSlot, LinkSite, EhSite, Position, InlineScope, Note, Warn, StaticField,
    }

    /// <summary>The symbols that also answer a static field's own address object (F2: IlCompiler.StaticAddress, one
    /// object per field). Not part of ISymbols: only a wave's log asks it, and only the compiler's symbols answer it.</summary>
    internal interface IStaticFields
    {
        IAddress StaticField(FieldDesc f);
    }

    /// <summary>One request: its kind, its arguments, the stand-in it was answered with (buffer) and the real answer.</summary>
    sealed class Req(R kind, object?[] args)
    {
        public readonly R Kind = kind;
        public readonly object?[] Args = args;
        public object? StandIn;
        public object? Answer;
        public bool Answered;
        /// <summary>The request was answered with the real object (PeekFunction): StandIn is that object.</summary>
        public bool Known;
    }

    /// <summary>A stand-in address: its number is known only after ApplyTo.</summary>
    sealed class StandInAddress(SymbolLog log, int req) : IAddress
    {
        public readonly SymbolLog Log = log;
        public readonly int Req = req;
        public int Address => throw new InvalidOperationException($"a stand-in address (request {Req}) was read before the wave was applied");
        public override string ToString() => "stand-in address #" + Req;
    }

    readonly ISymbols _inner = inner;
    readonly bool _buffer = buffer;
    readonly List<Req> _reqs = [];
    readonly Dictionary<LowFunction, int> _fnStandIns = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<LowGlobal, int> _globalStandIns = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<int, int> _typeIdStandIns = [], _slotStandIns = [], _posStandIns = [], _inlStandIns = [];
    readonly List<int> _own = [];
    bool _applied;
    int _nextNumber;

    public bool Buffering => _buffer;
    /// <summary>How many requests the method made (distinct or not), in order.</summary>
    public int Count => _reqs.Count;
    public MethodDesc? At => _inner.At;

    // ---- the requests
    public LowFunction Function(MethodDesc m) => (LowFunction)Ask(R.Function, [m], () => _inner.Function(m), _buffer ? PeekFunction?.Invoke(m) : null)!;
    public LowFunction Variant(MethodDesc m, Il2Native.IL.Memory.Variant v) => (LowFunction)Ask(R.Variant, [m, v], () => _inner.Variant(m, v), _buffer ? PeekVariant?.Invoke(m, v) : null)!;

    /// <summary>Buffering only (F2, Lower/ParallelLowering.cs): the function a Function request will be answered with when
    /// it exists already (null: not yet). The request is still recorded and replayed in order (the maker's side effects
    /// stay the serial loop's); only the body gets the real object at once instead of a stand-in, so lowering that reads
    /// it (its type, a guard's parameter count) reads the real one. ApplyTo checks that the replay answers the same.</summary>
    public Func<MethodDesc, LowFunction?>? PeekFunction { get; init; }
    /// <summary>As <see cref="PeekFunction"/>, for Variant requests.</summary>
    public Func<MethodDesc, Il2Native.IL.Memory.Variant, LowFunction?>? PeekVariant { get; init; }
    /// <summary>Buffering only: the type a function request's stand-in is given, from the method it names (Function, Variant,
    /// Dispatch, GuardFallback): the low IR's call takes its operands and result by the callee's type, so a stand-in with an
    /// empty one lowered a call with none (the cache job's parallel mode: GetArrayDataReference called with no array). Null from
    /// it: not known before the replay, and the method is lowered serially (WaveSerialOnlyException). Unset: an empty type.
    /// ApplyTo checks that the replay's function has the type the stand-in had.</summary>
    public Func<MethodDesc, LowSig?>? SigOf { get; init; }
    public LowFunction Dispatch(MethodDesc slot) => (LowFunction)Ask(R.Dispatch, [slot], () => _inner.Dispatch(slot))!;
    public LowFunction GuardFallback(MethodDesc slot, TypeDesc[] tested) => (LowFunction)Ask(R.GuardFallback, [slot, tested.Clone()], () => _inner.GuardFallback(slot, tested))!;
    public LowFunction Generated(SymbolKey key) => (LowFunction)Ask(R.Generated, [key], () => _inner.Generated(key))!;
    public LowFunction OwnFunction(string name, LowSig type)
    {
        if (!_buffer) return (LowFunction)Ask(R.OwnFunction, [name, type], () => _inner.OwnFunction(name, type))!;
        // (lowering fills this one; Patch moves its content into the one the target makes)
        var f = new LowFunction(name, type);
        int i = Add(R.OwnFunction, [name, type], f);
        _fnStandIns[f] = i;
        _own.Add(i);
        return f;
    }
    public int TypeId(TypeDesc t) => (int)Ask(R.TypeId, [t], () => _inner.TypeId(t))!;
    public void Constructed(TypeDesc t) => Ask(R.Constructed, [t], () => { _inner.Constructed(t); return null; });
    public IAddress Literal(string s) => (IAddress)Ask(R.Literal, [s], () => _inner.Literal(s))!;
    public IAddress StaticAddress(TypeDesc owner, int block) => (IAddress)Ask(R.StaticAddress, [owner, block], () => _inner.StaticAddress(owner, block))!;
    /// <summary>A static field's address (IStaticFields): one stand-in per field in this log, as the compiler keeps one
    /// object per field (IL/Opt/StaticLoads.cs knows a slot by its object).</summary>
    public IAddress StaticField(FieldDesc f)
    {
        if (_staticFields.TryGetValue(f, out var a)) return a;
        return _staticFields[f] = (IAddress)Ask(R.StaticField, [f], () => ((IStaticFields)_inner).StaticField(f))!;
    }
    readonly Dictionary<FieldDesc, IAddress> _staticFields = new();
    /// <summary>Not recorded and never buffered: data the compiler made before lowering, read as it is (null: none).</summary>
    public IAddress? Data(SymbolKey key) => _inner.Data(key);
    public LowGlobal Global(SymbolKey key) => (LowGlobal)Ask(R.Global, [key], () => _inner.Global(key))!;
    public int TableSlot(LowFunction f) => (int)Ask(R.TableSlot, [f], () => _inner.TableSlot(f))!;
    public IAddress LinkSite(string description) => (IAddress)Ask(R.LinkSite, [description], () => _inner.LinkSite(description))!;
    public IAddress EhSite(IReadOnlyList<(TypeDesc? Type, LowFunction? Filter, bool OnePass)> clauses)
    {
        var copy = new List<(TypeDesc?, LowFunction?, bool)>(clauses);
        return (IAddress)Ask(R.EhSite, [copy], () => _inner.EhSite(clauses))!;
    }
    public int Position(MethodDesc m, int ilOffset) => (int)Ask(R.Position, [m, ilOffset], () => _inner.Position(m, ilOffset))!;
    public int InlineScope(Il2Native.IL.Ir.InlineFrame? frame, MethodDesc bodyMethod) => (int)Ask(R.InlineScope, [frame, bodyMethod], () => _inner.InlineScope(frame, bodyMethod))!;
    public void Note(NoteKind kind, object? a = null, object? b = null, int i = 0) => Ask(R.Note, [kind, a, b, i], () => { _inner.Note(kind, a, b, i); return null; });
    public void Warn(string id, string message, MethodDesc? at, int ilOffset) => Ask(R.Warn, [id, message, at, ilOffset], () => { _inner.Warn(id, message, at, ilOffset); return null; });

    object? Ask(R kind, object?[] args, Func<object?> direct, object? known = null)
    {
        if (!_buffer)
        {
            var r = direct();
            int at = Add(kind, args, null);
            _reqs[at].Answer = r; _reqs[at].Answered = true;
            return r;
        }
        if (_applied) throw new InvalidOperationException("a request after the log was applied: " + kind);
        int i = Add(kind, args, null);
        // (an answer known already: the real object, kept to check the replay's)
        if (known != null) { _reqs[i].StandIn = known; _reqs[i].Known = true; return known; }
        object? standIn = kind switch
        {
            R.Function or R.Variant or R.Dispatch or R.GuardFallback => NewFunctionStandIn(i, StandInSig(kind, (MethodDesc)args[0]!)),
            R.Generated => NewFunctionStandIn(i, new LowSig([], [])),
            R.Literal or R.StaticAddress or R.StaticField or R.LinkSite or R.EhSite => new StandInAddress(this, i),
            R.Global => NewGlobalStandIn(i),
            R.TypeId => NewNumber(i, _typeIdStandIns, -(1 << 24)),
            R.TableSlot => NewNumber(i, _slotStandIns, -(1 << 24)),
            R.Position => NewNumber(i, _posStandIns, -2),
            R.InlineScope => NewNumber(i, _inlStandIns, -1),
            _ => null,
        };
        _reqs[i].StandIn = standIn;
        return standIn;
    }

    int Add(R kind, object?[] args, object? standIn)
    {
        _reqs.Add(new Req(kind, args) { StandIn = standIn });
        return _reqs.Count - 1;
    }

    LowSig StandInSig(R kind, MethodDesc m)
    {
        if (SigOf == null) return new LowSig([], []);
        return SigOf(m) ?? throw new WaveSerialOnlyException("the type of a " + kind + " request's function (" + m + ")");
    }

    LowFunction NewFunctionStandIn(int i, LowSig sig)
    {
        // (its type is the method's when SigOf knows it; otherwise unknown until ApplyTo: an empty one, so a reader fails visibly rather than with a plausible value)
        var f = new LowFunction("\u2039stand-in #" + i + "\u203a", sig);
        _fnStandIns[f] = i;
        return f;
    }

    LowGlobal NewGlobalStandIn(int i)
    {
        var g = new LowGlobal("‹stand-in #" + i + "›", VK.I32, false, 0);
        _globalStandIns[g] = i;
        return g;
    }

    /// <summary>A stand-in number: distinct within the log, counting down from <paramref name="top"/>.</summary>
    int NewNumber(int i, Dictionary<int, int> into, int top)
    {
        int n = top - _nextNumber++;
        into[n] = i;
        return n;
    }

    /// <summary>The stand-in function this log answered with, if <paramref name="f"/> is one (a guard's sanity check reads
    /// a function's type, which a stand-in does not have yet).</summary>
    public bool IsStandIn(LowFunction f) => _buffer && _fnStandIns.ContainsKey(f);

    // ---- after the wave
    /// <summary>Replays the requests to <paramref name="target"/> in the order they were made and keeps the answers.
    /// buffer false: nothing to do (the requests went to inner at once); replaying the log of a cached body uses
    /// <see cref="ReplayTo"/>.</summary>
    public void ApplyTo(ISymbols target)
    {
        if (!_buffer) return;
        if (_applied) throw new InvalidOperationException("the log was applied twice");
        _applied = true;
        for (int i = 0; i < _reqs.Count; i++)
        {
            var q = _reqs[i];
            q.Answer = Call(target, q);
            q.Answered = true;
            if (q.Known && !ReferenceEquals(q.Answer, q.StandIn))
                throw new InvalidOperationException($"request {i} ({q.Kind}) was answered with {q.StandIn} during the wave and with {q.Answer} in the replay");
            if (SigOf != null && !q.Known && q.StandIn is LowFunction sf && q.Kind != R.Generated && q.Answer is LowFunction rf && !sf.Sig.Equals(rf.Sig))
                throw new InvalidOperationException($"request {i} ({q.Kind}): the stand-in's type ({sf.Sig}) is not the replay's function's, {rf.Name} ({rf.Sig})");
        }
    }

    /// <summary>Replays a recorded (not buffered) log to another compile's symbols: what a cache hit does (piece 3).</summary>
    public void ReplayTo(ISymbols target)
    {
        foreach (var q in _reqs) Call(target, q);
    }

    object? Call(ISymbols t, Req q)
    {
        var a = q.Args;
        switch (q.Kind)
        {
            case R.Function: return t.Function((MethodDesc)a[0]!);
            case R.Variant: return t.Variant((MethodDesc)a[0]!, (Il2Native.IL.Memory.Variant)a[1]!);
            case R.Dispatch: return t.Dispatch((MethodDesc)a[0]!);
            case R.GuardFallback: return t.GuardFallback((MethodDesc)a[0]!, (TypeDesc[])a[1]!);
            case R.Generated: return t.Generated((SymbolKey)a[0]!);
            case R.OwnFunction: return t.OwnFunction((string)a[0]!, (LowSig)a[1]!);
            case R.TypeId: return t.TypeId((TypeDesc)a[0]!);
            case R.Constructed: t.Constructed((TypeDesc)a[0]!); return null;
            case R.Literal: return t.Literal((string)a[0]!);
            case R.StaticAddress: return t.StaticAddress((TypeDesc)a[0]!, (int)a[1]!);
            case R.StaticField: return ((IStaticFields)t).StaticField((FieldDesc)a[0]!);
            case R.Global: return t.Global((SymbolKey)a[0]!);
            case R.TableSlot: return t.TableSlot(Real((LowFunction)a[0]!));
            case R.LinkSite: return t.LinkSite((string)a[0]!);
            case R.EhSite:
            {
                var cs = (List<(TypeDesc?, LowFunction?, bool)>)a[0]!;
                var real = new List<(TypeDesc? Type, LowFunction? Filter, bool OnePass)>(cs.Count);
                foreach (var (ty, fi, op) in cs) real.Add((ty, fi is null ? null : Real(fi), op));
                return t.EhSite(real);
            }
            case R.Position: return t.Position((MethodDesc)a[0]!, (int)a[1]!);
            case R.InlineScope: return t.InlineScope((Il2Native.IL.Ir.InlineFrame?)a[0], (MethodDesc)a[1]!);
            case R.Note: t.Note((NoteKind)a[0]!, RealArg(a[1]), RealArg(a[2]), (int)a[3]!); return null;
            case R.Warn: t.Warn((string)a[0]!, (string)a[1]!, (MethodDesc?)a[2], (int)a[3]!); return null;
            default: throw new InvalidOperationException("no request kind " + q.Kind);
        }
    }

    /// <summary>The answer a stand-in stands for (the object itself when it is none of this log's).</summary>
    object? Answer(int req)
    {
        var q = _reqs[req];
        if (!q.Answered) throw new InvalidOperationException($"stand-in #{req} ({q.Kind}) has no answer: the log was not applied");
        return q.Answer;
    }

    LowFunction Real(LowFunction f) => _buffer && _fnStandIns.TryGetValue(f, out int i) ? (LowFunction)Answer(i)! : f;

    /// <summary>A note's argument with its stand-ins replaced (a tuple's items too: StableStatic's (fn, field, slot)).</summary>
    object? RealArg(object? a)
    {
        switch (a)
        {
            case null: return null;
            case LowFunction f: return Real(f);
            case LowGlobal g when _globalStandIns.TryGetValue(g, out int gi): return Answer(gi);
            case StandInAddress s: return AddressAnswer(s);
            case ITuple t when a.GetType().IsValueType:
            {
                bool changed = false;
                var items = new object?[t.Length];
                for (int k = 0; k < t.Length; k++) { items[k] = RealArg(t[k]); changed |= !ReferenceEquals(items[k], t[k]); }
                return changed ? Activator.CreateInstance(a.GetType(), items) : a;
            }
            default: return a;
        }
    }

    IAddress AddressAnswer(StandInAddress s)
    {
        if (s.Log != this) throw new InvalidOperationException($"a stand-in address of another method's log ({s}) in this method's body");
        return (IAddress)Answer(s.Req)!;
    }

    /// <summary>Rewrites the stand-ins in the function the method filled and in its OwnFunctions, then moves each
    /// OwnFunction's content into the function the target made for it. Call after <see cref="ApplyTo"/>.</summary>
    public void Patch(LowFunction f)
    {
        if (!_buffer) return;
        if (!_applied) throw new InvalidOperationException("Patch before ApplyTo");
        PatchBody(f);
        foreach (int i in _own)
        {
            var mine = (LowFunction)_reqs[i].StandIn!;
            var real = (LowFunction)_reqs[i].Answer!;
            PatchBody(mine);
            MoveContent(mine, real);
        }
    }

    void PatchBody(LowFunction f)
    {
        if (f.Body == null) { if (f.ForwardTo is { } fw) f.ForwardTo = Real(fw); return; }
        int k = -1;
        foreach (var ins in f.Body.Nodes())
        {
            k++;
            switch (ins.X)
            {
                case LowFunction w:
                {
                    var real = Real(w);
                    // (a table constant: LowBuilder.I32Fn's immediate is the slot, marked by the function in Ref)
                    if (ins.Op == Opc.Const && ins.I < 0)
                    {
                        if (!_slotStandIns.TryGetValue((int)ins.I, out int si)) throw Unmarked(f, k, "table slot " + ins.I);
                        ins.I = (int)Answer(si)!;
                    }
                    ins.X = real;
                    break;
                }
                case LowGlobal g when _globalStandIns.TryGetValue(g, out int gi): ins.X = Answer(gi); break;
                case StandInAddress s: ins.X = AddressAnswer(s); break;
                case TypeIdRef tr when tr.Id < 0:
                {
                    if (!_typeIdStandIns.TryGetValue(tr.Id, out int ti)) throw Unmarked(f, k, "type id " + tr.Id);
                    int id = (int)Answer(ti)!;
                    if (ins.Op == Opc.Const && ins.I == tr.Id) ins.I = id;
                    ins.X = TypeIdRef.Of(id);
                    break;
                }
            }
            if (ins.Pos < -1)
            {
                if (!_posStandIns.TryGetValue(ins.Pos, out int pi)) throw Unmarked(f, k, "position " + ins.Pos);
                ins.Pos = (int)Answer(pi)!;
            }
            if (ins.Scope < 0)
            {
                if (!_inlStandIns.TryGetValue(ins.Scope, out int ii)) throw Unmarked(f, k, "inline scope " + ins.Scope);
                ins.Scope = (int)Answer(ii)!;
            }
        }
        if (f.ForwardTo is { } fwd) f.ForwardTo = Real(fwd);
    }

    static Exception Unmarked(LowFunction f, int at, string what)
        => new InvalidOperationException($"{f.Name}, node {at}: a {what} that is no stand-in of this method's log (an unrouted request, or another log's)");

    // (every instance field but the identity the target gave the function: its name, type, index and order)
    static readonly FieldInfo[] s_moved = Array.FindAll(typeof(LowFunction).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
        fi => fi.Name is not (nameof(LowFunction.Name) or nameof(LowFunction.Sig) or nameof(LowFunction.Index) or nameof(LowFunction.Order)) && !fi.IsInitOnly);

    static void MoveContent(LowFunction from, LowFunction to)
    {
        if (ReferenceEquals(from, to)) return;
        foreach (var fi in s_moved) fi.SetValue(to, fi.GetValue(from));
        if (to.Body != null) to.Body.Function = to;
    }
}
