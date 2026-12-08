#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

/// <summary>The UTF-8 encoder idiom: a pattern rule over the shape "a
/// buffer of chars is turned into UTF-8 bytes by an encoder whose encoding is proven to be the stock UTF-8 with its
/// replacement fallback". Console.Out and Console.Error are writers of that shape (StreamWriter's flush encodes its
/// buffer with its encoder, and writes the bytes to its stream); so is any writer, of any language, that encodes with
/// the same <c>Encoder.GetBytes(ReadOnlySpan&lt;char&gt;, Span&lt;byte&gt;, bool)</c>. The stock libraries' IL stays as it is
/// (SPEC 10); the rule rewrites, in a body as the program is reached, a call of that signature on an encoder.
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
/// <para>What it does: the call becomes a call of <c>Il2Native.Runtime.Utf8Encoder.GetBytes</c>, which writes the same bytes: one
/// U+FFFD (EF BF BD) for each lone surrogate, a high surrogate at the end of the chars (flush false) kept in the encoder's own
/// state, <c>EncoderNLS._charLeftOver</c>, as the stock one keeps it, and the stock's ArgumentException when the destination is
/// too small. The stock encoder, its fallback buffers, their error paths and messages are not reached by it. The
/// destination of the bytes (the stream, the native write) is untouched: the stock IL still writes them.
/// IL2NATIVE_NO_CONSOLE_IDIOM=1 turns it off.</para></summary>
public static class ConsoleIdiom
{
    /// <summary>IL2NATIVE_NO_CONSOLE_IDIOM=1 (settable: the tests turn the rule off and on in one process).</summary>
    public static bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CONSOLE_IDIOM") == "1";
    /// <summary>IL2NATIVE_NO_UTF8_DECODER_IDIOM=1 (settable, as Off).</summary>
    public static bool DecoderOff = Environment.GetEnvironmentVariable("IL2NATIVE_NO_UTF8_DECODER_IDIOM") == "1";
    static readonly bool s_log = Environment.GetEnvironmentVariable("IL2NATIVE_CONSOLE_IDIOM_LOG") == "1";

    /// <summary>IL2NATIVE_NO_CONSOLE_TEXT=1 (settable, as Off): the console's writers stay the stock StreamWriter.</summary>
    public static bool TextOff = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CONSOLE_TEXT") == "1";
    /// <summary>SPEC 7 twins (f105), the rules broken: IL2NATIVE_CONSOLE_IDIOM_BREAK=1 and IL2NATIVE_CONSOLE_TEXT_BREAK=1 skip
    /// the proof that no UTF-8 encoding throws on invalid input (the idiom's and the console text rule's).</summary>
    static readonly bool s_idiomBreak = Environment.GetEnvironmentVariable("IL2NATIVE_CONSOLE_IDIOM_BREAK") == "1";
    static readonly bool s_textBreak = Environment.GetEnvironmentVariable("IL2NATIVE_CONSOLE_TEXT_BREAK") == "1";

    /// <summary>Whether a compilation has used the idiom since <see cref="Reset"/> (the tests ask).</summary>
    public static bool Applied { get; private set; }
    /// <summary>Whether a compilation has used the UTF-8 decoder idiom since <see cref="Reset"/>.</summary>
    public static bool DecoderApplied { get; private set; }
    /// <summary>Whether a compilation has proven the console's text rule since <see cref="Reset"/>.</summary>
    public static bool TextApplied { get; private set; }
    public static void Reset() { Applied = false; DecoderApplied = false; TextApplied = false; }

    /// <summary>Rewrites the encoder calls of the shape in the body, when the facts prove the encoder is the UTF-8 one.</summary>
    public static void Apply(Body body, RoundFacts? facts)
    {
        if (facts == null) return;
        var view = new RoundFactsView(facts);
        if (!DecoderOff) ApplyDecoder(body, view);
        if (!TextOff) ApplyText(body, view);
        if (Off) return;
        Node[]? calls = null;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Call && n.X is MethodDesc m && IsGetBytes(m)) calls = [.. calls ?? [], n];
        if (calls == null) return;
        var helper = Helper(body.Method.Context);
        if (helper == null || !Proven(body.Method.Context, view)) return;
        FactGuarded.Add(helper);
        foreach (var n in calls)
        {
            FactGuarded.Replaced((MethodDesc)n.X!, (CallKind)n.Sub != CallKind.Direct);
            n.X = helper;
            n.Sub = (byte)CallKind.Direct;
            n.Ovf = false;
        }
        Applied = true;
    }

    /// <summary>The UTF-8 decoder idiom, the same shape the other way: UTF8Encoding's byte-to-char workhorses,
    /// <c>GetCharCountCommon(byte*, int)</c> and <c>GetCharsCommon(byte*, int, char*, int, bool)</c>, which every
    /// GetCharCount, GetChars and GetString of a UTF8Encoding (and the console's wrapper of one) ends in, become
    /// <c>Il2Native.Runtime.Utf8Decoder</c>'s, which count and write the same chars (each invalid subsequence one U+FFFD) and
    /// throw the same overflow, without the general fallback machinery (DecoderFallbackBuffer, its recursion check and its
    /// messages). Proven when every UTF8Encoding has the replacement "�" decoder fallback its constructor gives it:
    /// every encoding constructed is of the UTF-8 family, none throws on invalid input (_isThrowException 0), and nothing
    /// sets a DecoderFallback (Encoding.set_DecoderFallback, the only way to change a read-only encoding's, on a Clone).
    /// IL2NATIVE_NO_UTF8_DECODER_IDIOM=1 turns it off.</summary>
    static void ApplyDecoder(Body body, RoundFactsView facts)
    {
        Node[]? calls = null;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Call && n.X is MethodDesc m && DecoderWorkhorse(m) != null) calls = [.. calls ?? [], n];
        if (calls == null) return;
        var ctx = body.Method.Context;
        if (ctx.SystemModule.GetType("Il2Native.Runtime"u8, "Utf8Decoder"u8, throwIfNotFound: false) is not MetadataType helper || !ProvenDecoder(ctx, facts)) return;
        foreach (var n in calls)
        {
            var (name, argc) = DecoderWorkhorse((MethodDesc)n.X!)!.Value;
            MethodDesc? h = null;
            foreach (var x in helper.GetMethods()) if (x.GetName() == name && x.Signature.IsStatic && x.Signature.Length == argc + 1) { h = x; break; }
            if (h == null) return;
            FactGuarded.Add(h);
            FactGuarded.Replaced((MethodDesc)n.X!, (CallKind)n.Sub != CallKind.Direct);
            n.X = h;
            n.Sub = (byte)CallKind.Direct;
            n.Ovf = false;
        }
        DecoderApplied = true;
    }

    /// <summary>The console's text rule: <c>Il2NativeConsole.PlainUtf8()</c> (System.Console's runtime boundary,
    /// Upstream/System.Console/Boundary/EngineConsole.cs) is true when every encoding the console can be given writes as
    /// a UTF-8 with the replacement "�" fallback: every encoding constructed is of the UTF-8 family, none throws on a lone
    /// surrogate (_isThrowException 0), and nothing sets an EncoderFallback (Encoding.set_EncoderFallback, the only way to
    /// change a read-only encoding's, on a Clone). Then the console's StreamWriter would hand the platform the text written
    /// with each lone surrogate as U+FFFD, which the boundary's writer writes as it is. The call becomes the constant
    /// true, so the constant propagation drops the stock writer's branch; unproven, the call stays (false: the stock
    /// writer). IL2NATIVE_NO_CONSOLE_TEXT=1 turns it off.</summary>
    static void ApplyText(Body body, RoundFactsView facts)
    {
        Node[]? calls = null;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Call && n.X is MethodDesc m && IsPlainUtf8(m)) calls = [.. calls ?? [], n];
        if (calls == null) return;
        var ctx = body.Method.Context;
        if (!ProvenText(ctx, facts)) return;
        var i32 = ctx.GetWellKnownType(WellKnownType.Int32);
        foreach (var n in calls)
        {
            FactGuarded.Replaced((MethodDesc)n.X!, false);
            n.Op = Opc.Const;
            n.Kind = VK.I32;
            n.SType = StackType.Int32;
            n.Type = i32;
            n.A = [];
            n.X = null;
            n.I = 1;
            n.Sub = 0;
            n.Ovf = false;
        }
        TextApplied = true;
    }

    static bool IsPlainUtf8(MethodDesc m) =>
        m.GetName() == "PlainUtf8" && m.Signature is { IsStatic: true, Length: 0 } sig && sig.ReturnType.Category == TypeFlags.Boolean
        && m.OwningType is MetadataType { Module: EcmaModule em } ot && ot.GetNamespace() == "System" && ot.GetName() == "Il2NativeConsole"
        && em.Assembly.GetName().Name == "System.Console";

    /// <summary>Every encoding the console can be given encodes as UTF-8 with the replacement "�" fallback.</summary>
    static bool ProvenText(TypeSystemContext ctx, RoundFactsView facts)
    {
        var sys = ctx.SystemModule;
        if (sys.GetType("System.Text"u8, "Encoding"u8, throwIfNotFound: false) is not MetadataType encoding) return Skip("text: the types are not as expected");
        if (!OnlyUtf8Encodings(facts, encoding, out var other)) return Skip("text: an encoding other than UTF-8's is constructed: " + other);
        if (!s_textBreak && !NoThrowingUtf8(sys, facts, out _)) return Skip("text: a UTF-8 encoding that throws on a lone surrogate");
        foreach (var x in encoding.GetMethods()) if (x.GetName() == "set_EncoderFallback" && facts.IsMarked(new MethodNode(x))) return Skip("text: an encoding's EncoderFallback is set");
        if (s_log) Console.Error.WriteLine("console text: applied");
        return true;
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
    static bool ProvenDecoder(TypeSystemContext ctx, RoundFactsView facts)
    {
        var sys = ctx.SystemModule;
        if (sys.GetType("System.Text"u8, "Encoding"u8, throwIfNotFound: false) is not MetadataType encoding) return Skip("decoder: the types are not as expected");
        if (!OnlyUtf8Encodings(facts, encoding, out var other)) return Skip("decoder: an encoding other than UTF-8's is constructed: " + other);
        if (!NoThrowingUtf8(sys, facts, out _)) return Skip("decoder: a UTF-8 encoding that throws on invalid input");
        foreach (var x in encoding.GetMethods()) if (x.GetName() == "set_DecoderFallback" && facts.IsMarked(new MethodNode(x))) return Skip("decoder: an encoding's DecoderFallback is set");
        if (s_log) Console.Error.WriteLine("utf-8 decoder idiom: applied");
        return true;
    }

    /// <summary>Every encoding constructed is of the UTF-8 family: UTF8Encoding, its sealed subclass (Encoding.UTF8 and the
    /// no-BOM one), and the console's wrapper, which hands out its inner encoding's encoder and decoder. A coarse read: only
    /// the answer (yes, or the first other encoding) is recorded, so a new UTF-8 encoding redoes no import.</summary>
    static bool OnlyUtf8Encodings(RoundFactsView facts, MetadataType encoding, out TypeDesc? other)
    {
        other = facts.Ask(new Cell('c', encoding), static s =>
        {
            // (the first by name of the constructed types, not arrays, outside the UTF-8 family; the first in the set on equal names)
            TypeDesc? first = null;
            string? firstName = null;
            foreach (var x in s)
            {
                var t = (TypeDesc)x;
                if (t.IsArray || Utf8Family(t)) continue;
                var name = t.ToString();
                if (first == null || string.CompareOrdinal(name, firstName) < 0) { first = t; firstName = name; }
            }
            return new Coarse.SingleAnswer(0, first);
        }).One as TypeDesc;
        return other == null;
    }

    static bool Utf8Family(TypeDesc t) => t is MetadataType { } ct && (ct.GetNamespace() == "System.Text" && ct.GetName() is "UTF8Encoding" or "ConsoleEncoding"
        || ct.GetName() == "UTF8EncodingSealed" && ct.ContainingType is MetadataType { } oc && oc.GetNamespace() == "System.Text" && oc.GetName() == "UTF8Encoding");

    /// <summary>No UTF8Encoding throws on invalid input: _isThrowException is 0 in every object (or, Top, no object has stored it
    /// yet: the optimistic end), so its fallbacks are the replacement "�" its constructor makes.</summary>
    static bool NoThrowingUtf8(ModuleDesc sys, RoundFactsView facts, out Val tv)
    {
        tv = Val.Bottom;
        if (sys.GetType("System.Text"u8, "UTF8Encoding"u8, throwIfNotFound: false) is not MetadataType utf8 || utf8.GetField("_isThrowException"u8) is not { } thr) return false;
        tv = facts.Value(new Cell('f', thr));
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
        ctx.SystemModule.GetType("Il2Native.Runtime"u8, "Utf8Encoder"u8, throwIfNotFound: false) is MetadataType t
            ? t.GetMethods().FirstOrDefault(x => x.GetName() == "GetBytes" && x.Signature.IsStatic && x.Signature.Length == 4) : null;

    /// <summary>The shape's facts, each read through the view (recorded for the import cache, and in the engine for the redo).
    /// Each answer only goes from proven to not proven as the facts descend.</summary>
    static bool Proven(TypeSystemContext ctx, RoundFactsView facts)
    {
        var sys = ctx.SystemModule;
        if (sys.GetType("System.Text"u8, "Encoder"u8, throwIfNotFound: false) is not MetadataType encoder
            || sys.GetType("System.Text"u8, "EncoderNLS"u8, throwIfNotFound: false) is not MetadataType nls
            || sys.GetType("System.Text"u8, "Encoding"u8, throwIfNotFound: false) is not MetadataType encoding) return Skip("the types are not as expected");
        // (the encoder classes constructed, read coarsely: none, the one, or many. None proves the shape only in an optimistic
        // view (the worklist's, the engine's): no encoder made yet, and it holds until another is made)
        var made = facts.Ask(new Cell('c', encoder), static s =>
        {
            var notArrays = new List<object>();
            foreach (var x in s) if (!((TypeDesc)x).IsArray) notArrays.Add(x);
            return Coarse.Single(notArrays);
        });
        if (!(facts.Optimistic && made.Count == 0) && (made.Count != 1 || made.One != nls)) return Skip("encoders constructed: " + (made.Count == 0 ? "none" : made.One?.ToString() ?? "several"));
        // (every encoding the program constructs is of the UTF-8 family, so every encoder is UTF-8's)
        if (!OnlyUtf8Encodings(facts, encoding, out var other)) return Skip("an encoding other than UTF-8's is constructed: " + other);
        // (and none of them throws on invalid input)
        var tv = Val.Bottom;
        if (sys.GetType("System.Text"u8, "UTF8Encoding"u8, throwIfNotFound: false) is not MetadataType { } || !NoThrowingUtf8(sys, facts, out tv)
            // (IL2NATIVE_CONSOLE_IDIOM_FORCE=1, a test aid that is not sound: skips this fact, to run the helper where the proof does not hold yet)
            && Environment.GetEnvironmentVariable("IL2NATIVE_CONSOLE_IDIOM_FORCE") != "1" && !s_idiomBreak)
        {
            if (s_log && sys.GetType("System.IO"u8, "StreamWriter"u8, throwIfNotFound: false) is MetadataType sw && facts.Rounds is { } rf)
                foreach (var c in sw.GetMethods()) if (c.IsConstructor && c.Signature.Length == 4) Console.Error.WriteLine("console idiom: StreamWriter ctor encoding argument: " + rf.Arg(c, 2) + ", stream " + rf.Arg(c, 1));
            return Skip("a UTF-8 encoding that throws on invalid input: _isThrowException is " + tv);
        }
        foreach (var x in encoding.GetMethods()) if (x.GetName() == "set_EncoderFallback" && facts.IsMarked(new MethodNode(x))) return Skip("an encoding's EncoderFallback is set");
        foreach (var x in encoder.GetMethods()) if (x.GetName() == "set_Fallback" && facts.IsMarked(new MethodNode(x))) return Skip("an encoder's Fallback is set");
        if (s_log) Console.Error.WriteLine("console idiom: applied (encoders: EncoderNLS over UTF8EncodingSealed)");
        return true;
    }

    static bool Skip(string why)
    {
        if (s_log) Console.Error.WriteLine("console idiom: not applied: " + why);
        return false;
    }
}

/// <summary>The facts a fact-guarded rule reads, as an <see cref="IFactView"/>: each read is a
/// cell of the node being processed, so the import is made again when the answer descends, and a coarse read (<see cref="Ask"/>)
/// records only its answer. Only what the rules read is offered.</summary>
sealed class RoundFactsView(RoundFacts facts) : IFactView
{
    /// <summary>The rounds' facts behind the view (for the log's extra lines only).</summary>
    public RoundFacts? Rounds => facts;
    /// <summary>Top is "no contribution yet" (the engine's view and the worklist's live one): read as the optimistic end.</summary>
    public bool Optimistic => true;

    public Val Value(Cell c) => c.Kind switch
    {
        'f' => facts.Field((FieldDesc)c.Key),
        _ => throw new NotSupportedException("idiom read " + c),
    };

    public TypeSet Types(Cell c) => throw new NotSupportedException("idiom read " + c);

    public IReadOnlyCollection<object> Set(Cell c) => c.Kind switch
    {
        'c' => facts.ConstructedOf((TypeDesc)c.Key),
        _ => throw new NotSupportedException("idiom read " + c),
    };

    public T Ask<T>(Cell c, Func<IReadOnlyCollection<object>, T> question) =>
        RoundFacts.Current is { } v ? v.Ask(c, question) : question(Set(c));

    public bool IsMarked(DepNode n) => n is MethodNode { Method: var m } ? facts.Reached(m) : throw new NotSupportedException("idiom read " + n);
}
