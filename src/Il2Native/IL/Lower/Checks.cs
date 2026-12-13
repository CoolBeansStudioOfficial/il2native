using Il2Native.IL.Ir;
#nullable enable

namespace Il2Native.IL.Lower;

// The checked build (il2native --checked; the suites' checked mode), what the operation-tree front end's checked
// build was: the module is the same program with the runtime's checks on (Rt.Checked is 1, folded at import:
// Ir/Constants.cs), so
//   - freed memory is poisoned (the count word 0x0EAD0000, the type word 0x7EAD0000, the rest 0xDD) and never used
//     again (Runtime.cs, FreeBlock): a reference used after its object was freed reads the poison;
//   - rt.release traps on a release too many (an object whose count is zero, being destroyed, or freed) and rt.retain
//     on a count of a freed object;
//   - every function is validated (as in every build of the IL front end).
public sealed partial class IlCompiler
{
    bool _checked;
    // (a compiler starts as the shipped build: the importer's folding is process-wide)
    readonly bool _checkedReset = ResetChecked();
    static bool ResetChecked() { Ir.Constants.CheckedBuild = false; return true; }

    /// <summary>The checked build: the runtime's checks that trap on a release too many and a use after a free.</summary>
    public bool Checked { get => _checked; set { _checked = value; Ir.Constants.CheckedBuild = value; } }

    const int PoisonedCount = 0x0EAD0000;

    /// <summary>IL2NATIVE_CHECK_LIVE=1 (with the checked build): a field or element read through an object whose memory was freed traps (rt.check_live: the
    /// object's count word is the poison), as a retain or release of it would. Without it such a read sees the poison bytes, or in the shipped build the
    /// old contents, silently.</summary>
    internal static readonly bool s_checkLive = System.Environment.GetEnvironmentVariable("IL2NATIVE_CHECK_LIVE") == "1";
    LowFunction? _checkLive;
    internal bool CheckLiveOn => _checked && s_checkLive;
    internal LowFunction CheckLive
    {
        get
        {
            if (_checkLive != null) return _checkLive;
            if (InJob) return StandFn("rt.check_live", "rt.check_live", new LowSig([VK.I32], [VK.I32]), () => CheckLive); // (at the join)
            var f = Module.AddFunction("rt.check_live", new LowSig([VK.I32], [VK.I32]));
            var e = new LowBuilder(f);
            e.Get(0);
            e.If();
            e.Get(0); e.Load(LOp.I32Load); e.I32(PoisonedCount); e.Op(LOp.I32Eq);
            e.If(); e.Unreachable(); e.End();
            e.End();
            e.Get(0);
            return _checkLive = f;
        }
    }

    /// <summary>At the start of rt.retain (release false) or rt.release: the checked build's trap.</summary>
    internal void CheckedCount(LowBuilder e, bool release)
    {
        if (!_checked) return;
        int t = e.AddLocal(VK.I32);
        e.Get(0);
        e.If();
        e.Get(0); e.Load(LOp.I32Load); e.Tee(t); e.I32(PoisonedCount); e.Op(LOp.I32Eq);
        if (release) { e.Get(t); e.Op(LOp.I32Eqz); e.Op(LOp.I32Or); }
        e.If(); e.Unreachable(); e.End();
        e.End();
    }
}
