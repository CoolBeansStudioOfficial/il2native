#nullable enable
using System;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Reach;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Wasm.IL.Lower;

/// <summary>The UTF-8 encoder idiom (docs/SIZE-HELLO.md section 8, docs/IDIOMS.md): a pattern rule over the shape "a
/// buffer of chars is turned into UTF-8 bytes by an encoder whose encoding is proven to be the stock UTF-8 with its
/// replacement fallback". Console.Out and Console.Error are writers of that shape (StreamWriter's flush encodes its
/// buffer with its encoder, and writes the bytes to its stream); so is any writer, of any language, that encodes with
/// the same <c>Encoder.GetBytes(ReadOnlySpan&lt;char&gt;, Span&lt;byte&gt;, bool)</c>. The stock libraries' IL stays as it is
/// (SPEC 9); the rule rewrites, in a body as the program is reached, a call of that signature on an encoder.
///
/// <para>The shape, from the round before's facts (RoundFacts), each only removing code as the rounds go on:</para>
/// <list type="bullet">
/// <item>the only encoder class the program constructs is <c>EncoderNLS</c> (no other encoder, no program's own subclass);</item>
/// <item>every <c>EncoderNLS</c>'s encoding is of one exact type, <c>UTF8Encoding.UTF8EncodingSealed</c>: the type of
/// <c>Encoding.UTF8</c> and of the no-BOM one, which a program cannot construct otherwise and whose constructor gives it the
/// replacement "�" fallback. A program that gives any encoder another encoding (Console.OutputEncoding, a writer over
/// UTF-16, Latin-1 or a throwing UTF-8) has a field of another type: the stock path;</item>
/// <item>nothing the program reaches sets an EncoderFallback: neither <c>Encoding.set_EncoderFallback</c> (the only way to
/// change a read-only encoding's fallback, on a Clone) nor <c>Encoder.set_Fallback</c>.</item>
/// </list>
///
/// <para>What it does: the call becomes a call of <c>Il2Wasm.Runtime.Utf8Encoder.GetBytes</c>, which writes the same bytes: one
/// U+FFFD (EF BF BD) for each lone surrogate, a high surrogate at the end of the chars (flush false) kept in the encoder's own
/// state, <c>EncoderNLS._charLeftOver</c>, as the stock one keeps it, and the stock's ArgumentException when the destination is
/// too small. The stock encoder, its fallback buffers, their error paths and messages are not reached by it. The
/// destination of the bytes (the stream, the native write) is untouched: the stock IL still writes them.
/// IL2WASM_NO_CONSOLE_IDIOM=1 turns it off.</para></summary>
public static class ConsoleIdiom
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2WASM_NO_CONSOLE_IDIOM") == "1";
    static readonly bool s_log = Environment.GetEnvironmentVariable("IL2WASM_CONSOLE_IDIOM_LOG") == "1";

    /// <summary>Whether a compilation has used the idiom since <see cref="Reset"/> (the tests ask).</summary>
    public static bool Applied { get; private set; }
    public static void Reset() => Applied = false;

    /// <summary>Rewrites the encoder calls of the shape in the body, when the facts prove the encoder is the UTF-8 one.</summary>
    public static void Apply(Body body, RoundFacts? facts)
    {
        if (Off || facts == null) return;
        Node[]? calls = null;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Call && n.X is MethodDesc m && IsGetBytes(m)) calls = [.. calls ?? [], n];
        if (calls == null) return;
        var helper = Helper(body.Method.Context);
        if (helper == null || !Proven(body.Method.Context, facts)) return;
        foreach (var n in calls)
        {
            n.X = helper;
            n.Sub = (byte)CallKind.Direct;
            n.Ovf = false;
        }
        Applied = true;
    }

    /// <summary>Encoder.GetBytes(ReadOnlySpan&lt;char&gt;, Span&lt;byte&gt;, bool), or EncoderNLS's override of it.</summary>
    static bool IsGetBytes(MethodDesc m)
    {
        var sig = m.Signature;
        if (sig.IsStatic || sig.Length != 3 || m.GetName() != "GetBytes" || sig.ReturnType.Category != TypeFlags.Int32 || sig[2].Category != TypeFlags.Boolean) return false;
        if (m.OwningType is not MetadataType { Module: EcmaModule } ot || ot.GetNamespace() != "System.Text" || ot.GetName() is not ("Encoder" or "EncoderNLS")) return false;
        return IsSpanOf(sig[0], "ReadOnlySpan`1", TypeFlags.Char) && IsSpanOf(sig[1], "Span`1", TypeFlags.Byte);
    }

    static bool IsSpanOf(TypeDesc t, string name, TypeFlags element) =>
        t is MetadataType { HasInstantiation: true } mt && mt.GetNamespace() == "System" && mt.GetName() == name && mt.Instantiation[0].Category == element;

    static MethodDesc? Helper(TypeSystemContext ctx) =>
        ctx.SystemModule.GetType("Il2Wasm.Runtime"u8, "Utf8Encoder"u8, throwIfNotFound: false) is MetadataType t
            ? t.GetMethods().FirstOrDefault(x => x.GetName() == "GetBytes" && x.Signature.IsStatic && x.Signature.Length == 4) : null;

    /// <summary>The shape's facts (each read goes through RoundFacts, so the import cache records it).</summary>
    static bool Proven(TypeSystemContext ctx, RoundFacts facts)
    {
        var sys = ctx.SystemModule;
        if (sys.GetType("System.Text"u8, "Encoder"u8, throwIfNotFound: false) is not MetadataType encoder
            || sys.GetType("System.Text"u8, "EncoderNLS"u8, throwIfNotFound: false) is not MetadataType nls
            || sys.GetType("System.Text"u8, "Encoding"u8, throwIfNotFound: false) is not MetadataType encoding) return Skip("the types are not as expected");
        var made = facts.ConstructedOf(encoder);
        if (made.Length != 1 || made[0] != nls) return Skip("encoders constructed: " + string.Join(", ", made.Select(t => t.ToString())));
        if (nls.GetField("_encoding"u8) is not { } field) return Skip("EncoderNLS has no _encoding");
        var v = facts.Field(field);
        if (v.State is not (Val.S.NonNull or Val.S.Typed) || v.Type is not MetadataType et || et.GetName() != "UTF8EncodingSealed"
            || et.ContainingType is not MetadataType { } outer || outer.GetName() != "UTF8Encoding" || outer.GetNamespace() != "System.Text")
            return Skip("the encoders' encoding is " + v + "; encodings constructed: " + string.Join(", ", facts.ConstructedOf(encoding).Select(t => t.ToString())));
        foreach (var x in encoding.GetMethods()) if (x.GetName() == "set_EncoderFallback" && facts.Reached(x)) return Skip("an encoding's EncoderFallback is set");
        foreach (var x in encoder.GetMethods()) if (x.GetName() == "set_Fallback" && facts.Reached(x)) return Skip("an encoder's Fallback is set");
        if (s_log) Console.Error.WriteLine("console idiom: applied (encoders: EncoderNLS over UTF8EncodingSealed)");
        return true;
    }

    static bool Skip(string why)
    {
        if (s_log) Console.Error.WriteLine("console idiom: not applied: " + why);
        return false;
    }
}
