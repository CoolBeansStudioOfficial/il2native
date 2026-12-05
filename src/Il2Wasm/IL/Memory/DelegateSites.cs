#nullable enable
using System;
using System.Collections.Generic;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// Delegate targets by creation (docs/design/SHIFT-5.md 2.2a, 3.2): a delegate value's memory type set carries pseudo-types
// (D, target type), so the groups graph gives each its own target hub instead of one per delegate type. STUB (shift 5 piece
// `delegates` replaces the bodies, never the signatures): no pseudo-types, which is today's one target hub per D.
public sealed partial class ProgramSolution
{
    /// <summary>The pseudo-types of the program's delegates: (pseudo id, delegate type D, target type or null for a delegate
    /// with no target). Ids come after the constructed types' ids and are stable by (D's id, the target's id). Stub: none.</summary>
    public IReadOnlyList<(int Pseudo, TypeDesc Delegate, TypeDesc? Target)> DelegatePseudoTypes => [];

    /// <summary>The delegate type of a pseudo-type id; null for an ordinary type id. Stub: always null.</summary>
    public TypeDesc? DelegateOfPseudo(int id) => null;

    /// <summary>Whether delegate sets hold pseudo ids in place of D's own id (D's own id keeps meaning "a D whose target is
    /// not known"). Off until hook E (Groups.cs reads the raw sets and projects pseudo ids to their nodes) merges; the commit
    /// that merges hook E turns it on. IL2WASM_DELEGATE_PSEUDO=1 turns it on for tests. Stub: always off.</summary>
    public static bool DelegatePseudoOn => false;
}
