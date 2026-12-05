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
/// <item>every encoding the program constructs is of the UTF-8 family (<c>UTF8Encoding</c>, its sealed subclass, and the
/// console's wrapper of one), and every <c>UTF8Encoding</c> has <c>_isThrowException</c> 0, so its constructor gave it the
/// replacement "�" fallback. A program with another encoding (UTF-16, Latin-1, ASCII, a user's) or a throwing UTF-8
/// takes the stock path;</item>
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
    public static readonly bool DecoderOff = Environment.GetEnvironmentVariable("IL2WASM_NO_UTF8_DECODER_IDIOM") == "1";
    static readonly bool s_log = Environment.GetEnvironmentVariable("IL2WASM_CONSOLE_IDIOM_LOG") == "1";

    /// <summary>Whether a compilation has used the idiom since <see cref="Reset"/> (the tests ask).</summary>
    public static bool Applied { get; private set; }
    /// <summary>Whether a compilation has used the UTF-8 decoder idiom since <see cref="Reset"/>.</summary>
    public static bool DecoderApplied { get; private set; }
    public static void Reset() { Applied = false; DecoderApplied = false; }

    /// <summary>Rewrites the encoder calls of the shape in the body, when the facts prove the encoder is the UTF-8 one.</summary>
    public static void Apply(Body body, RoundFacts? facts)
    {
        if (facts == null) return;
        if (!DecoderOff) ApplyDecoder(body, facts);
        if (Off) return;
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

    /// <summary>The UTF-8 decoder idiom, the same shape the other way: UTF8Encoding's byte-to-char workhorses,
    /// <c>GetCharCountCommon(byte*, int)</c> and <c>GetCharsCommon(byte*, int, char*, int, bool)</c>, which every
    /// GetCharCount, GetChars and GetString of a UTF8Encoding (and the console's wrapper of one) ends in, become
    /// <c>Il2Wasm.Runtime.Utf8Decoder</c>'s, which count and write the same chars (each invalid subsequence one U+FFFD) and
    /// throw the same overflow, without the general fallback machinery (DecoderFallbackBuffer, its recursion check and its
    /// messages). Proven when every UTF8Encoding has the replacement "�" decoder fallback its constructor gives it:
    /// every encoding constructed is of the UTF-8 family, none throws on invalid input (_isThrowException 0), and nothing
    /// sets a DecoderFallback (Encoding.set_DecoderFallback, the only way to change a read-only encoding's, on a Clone).
    /// IL2WASM_NO_UTF8_DECODER_IDIOM=1 turns it off.</summary>
    static void ApplyDecoder(Body body, RoundFacts facts)
    {
        Node[]? calls = null;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Call && n.X is MethodDesc m && DecoderWorkhorse(m) != null) calls = [.. calls ?? [], n];
        if (calls == null) return;
        var ctx = body.Method.Context;
        if (ctx.SystemModule.GetType("Il2Wasm.Runtime"u8, "Utf8Decoder"u8, throwIfNotFound: false) is not MetadataType helper || !ProvenDecoder(ctx, facts)) return;
        foreach (var n in calls)
        {
            var (name, argc) = DecoderWorkhorse((MethodDesc)n.X!)!.Value;
            var h = helper.GetMethods().FirstOrDefault(x => x.GetName() == name && x.Signature.IsStatic && x.Signature.Length == argc + 1);
            if (h == null) return;
            n.X = h;
            n.Sub = (byte)CallKind.Direct;
            n.Ovf = false;
        }
        DecoderApplied = true;
    }

    /// <summary>The helper's name and the argument count, when m is UTF8Encoding.GetCharCountCommon(byte*, int) or
    /// GetCharsCommon(byte*, int, char*, int, bool).</summary>
    static (string, int)? DecoderWorkhorse(MethodDesc m)
    {
        var sig = m.Signature;
        if (sig.IsStatic || sig.ReturnType.Category != TypeFlags.Int32 || sig.Length < 2 || !sig[0].IsPointer || sig[1].Category != TypeFlags.Int32) return null;
        if (m.OwningType is not MetadataType { Module: EcmaModule } ot || ot.GetNamespace() != "System.Text" || ot.GetName() != "UTF8Encoding" || ot.ContainingType != null) return null;
        return m.GetName() switch
        {
            "GetCharCountCommon" when sig.Length == 2 => ("GetCharCount", 2),
            "GetCharsCommon" when sig.Length == 5 && sig[2].IsPointer && sig[3].Category == TypeFlags.Int32 && sig[4].Category == TypeFlags.Boolean => ("GetChars", 5),
            _ => null,
        };
    }

    /// <summary>Every UTF8Encoding the program has decodes with the replacement "�" fallback.</summary>
    static bool ProvenDecoder(TypeSystemContext ctx, RoundFacts facts)
    {
        var sys = ctx.SystemModule;
        if (sys.GetType("System.Text"u8, "Encoding"u8, throwIfNotFound: false) is not MetadataType encoding) return Skip("decoder: the types are not as expected");
        if (!OnlyUtf8Encodings(facts, encoding, out var other)) return Skip("decoder: an encoding other than UTF-8's is constructed: " + other);
        if (!NoThrowingUtf8(sys, facts)) return Skip("decoder: a UTF-8 encoding that throws on invalid input");
        foreach (var x in encoding.GetMethods()) if (x.GetName() == "set_DecoderFallback" && facts.Reached(x)) return Skip("decoder: an encoding's DecoderFallback is set");
        if (s_log) Console.Error.WriteLine("utf-8 decoder idiom: applied");
        return true;
    }

    static bool OnlyUtf8Encodings(RoundFacts facts, MetadataType encoding, out TypeDesc? other)
    {
        other = null;
        foreach (var t in facts.ConstructedOf(encoding))
            if (!(t is MetadataType { } ct && (ct.GetNamespace() == "System.Text" && ct.GetName() is "UTF8Encoding" or "ConsoleEncoding"
                || ct.GetName() == "UTF8EncodingSealed" && ct.ContainingType is MetadataType { } oc && oc.GetNamespace() == "System.Text" && oc.GetName() == "UTF8Encoding")))
            { other = t; return false; }
        return true;
    }

    static bool NoThrowingUtf8(ModuleDesc sys, RoundFacts facts)
    {
        if (sys.GetType("System.Text"u8, "UTF8Encoding"u8, throwIfNotFound: false) is not MetadataType utf8 || utf8.GetField("_isThrowException"u8) is not { } thr) return false;
        var tv = facts.Field(thr);
        return facts.Optimistic && tv.State == Val.S.Top || tv.IsConst && tv.V == 0;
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
        // (the worklist's live view starts optimistic: no encoder made yet proves the shape, and it holds until another is made)
        if (!(facts.Optimistic && made.Length == 0) && (made.Length != 1 || made[0] != nls)) return Skip("encoders constructed: " + string.Join(", ", made.Select(t => t.ToString())));
        // (every encoding the program constructs is of the UTF-8 family: UTF8Encoding, its sealed subclass (Encoding.UTF8 and the
        // no-BOM one), and the console's wrapper, which hands out its inner encoding's encoder; so every encoder is UTF-8's)
        foreach (var t in facts.ConstructedOf(encoding))
            if (!(t is MetadataType { } ct && (ct.GetNamespace() == "System.Text" && ct.GetName() is "UTF8Encoding" or "ConsoleEncoding"
                || ct.GetName() == "UTF8EncodingSealed" && ct.ContainingType is MetadataType { } oc && oc.GetNamespace() == "System.Text" && oc.GetName() == "UTF8Encoding")))
                return Skip("an encoding other than UTF-8's is constructed: " + t);
        // (and none of them throws on invalid input: UTF8Encoding's _isThrowException is 0 in every object, so its encoder
        // fallback is the replacement "�" its constructor makes)
        if (sys.GetType("System.Text"u8, "UTF8Encoding"u8, throwIfNotFound: false) is not MetadataType utf8 || utf8.GetField("_isThrowException"u8) is not { } thr) return Skip("UTF8Encoding is not as expected");
        var tv = facts.Field(thr);
        // (IL2WASM_CONSOLE_IDIOM_FORCE=1, a test aid that is not sound: skips this fact, to run the helper where the proof does not hold yet)
        if (!(facts.Optimistic && tv.State == Val.S.Top) && (!tv.IsConst || tv.V != 0) && Environment.GetEnvironmentVariable("IL2WASM_CONSOLE_IDIOM_FORCE") != "1")
        {
            if (s_log && sys.GetType("System.IO"u8, "StreamWriter"u8, throwIfNotFound: false) is MetadataType sw)
                foreach (var c in sw.GetMethods().Where(x => x.IsConstructor && x.Signature.Length == 4)) Console.Error.WriteLine("console idiom: StreamWriter ctor encoding argument: " + facts.Arg(c, 2) + ", stream " + facts.Arg(c, 1));
            return Skip("a UTF-8 encoding that throws on invalid input: _isThrowException is " + tv);
        }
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
