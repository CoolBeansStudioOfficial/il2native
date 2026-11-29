#nullable enable
using System;
using System.Linq;
using Il2Wasm.IL.Reach;
using Internal.IL;
using Internal.IL.Stubs;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Wasm.IL.Lower;

/// <summary>The UTF-8 stream writer idiom (docs/SIZE-HELLO.md section 8): a pattern rule over the shape
/// "every StreamWriter in the program encodes with the stock UTF-8 encoding and its replacement fallback". Console.Out
/// and Console.Error are StreamWriters of that shape, and the stock libraries' IL stays as it is (SPEC 9): what changes is
/// how the compiler lowers one private method, StreamWriter.Flush(bool, bool), when the whole program's facts prove the
/// shape.
///
/// <para>The shape, from the round before's facts (RoundFacts), all of them monotone (each only removes code):</para>
/// <list type="bullet">
/// <item>every StreamWriter's <c>_encoding</c> is of one exact type: <c>UTF8Encoding.UTF8EncodingSealed</c> (the
/// <c>Encoding.UTF8</c> and the no-BOM one: the encodings a program cannot make otherwise, and whose encoder fallback is
/// the replacement "�" fixed by their constructor), or the console's <c>ConsoleEncoding</c> wrapping one (whose
/// encoder is the wrapped one's), and its <c>_encoder</c> is an <c>EncoderNLS</c>;</item>
/// <item>nothing the program reaches sets an Encoding's EncoderFallback (<c>Encoding.set_EncoderFallback</c> is not
/// reached: it is the only way to change a read-only encoding's fallback, on a Clone). That is the program's way to a
/// UTF-8 encoder that throws or replaces with another string. A program that changes Console.OutputEncoding, or makes its
/// own StreamWriter over another encoding, has a field of another type, and takes the stock path.</item>
/// </list>
///
/// <para>What it does: the stub body of Flush(bool, bool) is one call, to <c>Il2Wasm.Runtime.Utf8StreamWriter.Flush</c>,
/// which does what the stock body does (the preamble, the buffer, the stream's Write and Flush, the dangling high
/// surrogate in the encoder's own state) with the UTF-8 transcoding done in place. The stock body's encoder, with its
/// fallback buffers, its overflow and recursion errors and their messages, is not reached. The output bytes are the
/// same: the stock encoder with a replacement fallback writes one U+FFFD (EF BF BD) for each lone surrogate, as the
/// helper does. Any other path to the encoder (WriteAsync, FlushAsync) keeps the stock code, with the same state field.
/// IL2WASM_NO_CONSOLE_IDIOM=1 turns it off.</para></summary>
public static class ConsoleIdiom
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2WASM_NO_CONSOLE_IDIOM") == "1";
    static readonly bool s_log = Environment.GetEnvironmentVariable("IL2WASM_CONSOLE_IDIOM_LOG") == "1";

    /// <summary>Whether a compilation has used the idiom since <see cref="Reset"/> (the tests ask).</summary>
    public static bool Applied { get; private set; }
    public static void Reset() => Applied = false;

    /// <summary>The stub IL for m when m is StreamWriter.Flush(bool, bool) and the facts prove the shape, else null (the
    /// stock IL). Every fact is read through RoundFacts' accessors, so the import cache records them.</summary>
    public static MethodIL? Replace(MethodDesc m, RoundFacts? facts)
    {
        if (Off || facts == null || m.Signature.IsStatic || m.Signature.Length != 2 || m.GetName() != "Flush") return null;
        if (m.OwningType is not EcmaType { Name: var _ } sw || sw.GetName() != "StreamWriter" || sw.GetNamespace() != "System.IO") return null;
        if (m.Signature[0].Category != TypeFlags.Boolean || m.Signature[1].Category != TypeFlags.Boolean || !m.Signature.ReturnType.IsVoid) return null;
        var ctx = m.Context;
        if (ctx.SystemModule.GetType("Il2Wasm.Runtime"u8, "Utf8StreamWriter"u8, throwIfNotFound: false) is not MetadataType helperType) return null;
        var helper = helperType.GetMethods().FirstOrDefault(x => x.GetName() == "Flush" && x.Signature.IsStatic && x.Signature.Length == 3);
        if (helper == null || sw.Module != ctx.SystemModule) return null;

        // (the shape)
        var encoding = sw.GetField("_encoding"u8);
        var encoder = sw.GetField("_encoder"u8);
        if (encoding == null || encoder == null) return Skip(m, "StreamWriter's fields are not as expected");
        if (Exact(facts.Field(encoder), ctx, "System.Text", "EncoderNLS") == null) return Skip(m, "_encoder is not one exact EncoderNLS: " + facts.Field(encoder));
        var et = Exact(facts.Field(encoding), null, null, null);
        if (et is not MetadataType emt) return Skip(m, "_encoding is not of one exact type: " + facts.Field(encoding));
        if (!IsSealedUtf8(emt))
        {
            if (emt.GetName() != "ConsoleEncoding" || emt.GetNamespace() != "System.Text" || emt.GetField("_encoding"u8) is not { } inner
                || Exact(facts.Field(inner), null, null, null) is not MetadataType it || !IsSealedUtf8(it))
                return Skip(m, "_encoding is " + emt + ", not UTF-8 or the console's wrapper of it");
        }
        if (ctx.SystemModule.GetType("System.Text"u8, "Encoding"u8, throwIfNotFound: false) is not MetadataType encodingType) return null;
        foreach (var x in encodingType.GetMethods())
            if (x.GetName() == "set_EncoderFallback" && facts.Reached(x)) return Skip(m, "a program that sets an EncoderFallback");

        var e = new ILEmitter();
        var c = e.NewCodeStream();
        c.EmitLdArg(0); c.EmitLdArg(1); c.EmitLdArg(2);
        c.Emit(ILOpcode.call, e.NewToken(helper));
        c.Emit(ILOpcode.ret);
        Applied = true;
        if (s_log) Console.Error.WriteLine("console idiom: StreamWriter.Flush -> " + helper + " (" + emt + ")");
        return e.Link(m);
    }

    static MethodIL? Skip(MethodDesc m, string why)
    {
        if (s_log) Console.Error.WriteLine("console idiom: not applied: " + why);
        return null;
    }

    /// <summary>UTF8Encoding.UTF8EncodingSealed: the nested class of Encoding.UTF8 and the no-BOM encoding.</summary>
    static bool IsSealedUtf8(MetadataType t) =>
        t.GetName() == "UTF8EncodingSealed" && t.ContainingType is MetadataType { } o && o.GetName() == "UTF8Encoding" && o.GetNamespace() == "System.Text";

    /// <summary>The one exact type a field's value has (null or an object of exactly it), when it has one; with a name,
    /// only that type.</summary>
    static TypeDesc? Exact(Val v, TypeSystemContext? ctx, string? ns, string? name)
    {
        if (v.State is not (Val.S.NonNull or Val.S.Typed) || v.Type == null) return null;
        if (name != null && (v.Type is not MetadataType mt || mt.GetName() != name || mt.GetNamespace() != ns)) return null;
        return v.Type;
    }
}
