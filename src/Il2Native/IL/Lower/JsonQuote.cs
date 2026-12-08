#nullable enable
using System.Text;

namespace Il2Native.IL.Lower;

/// <summary>A string as a JSON string literal (quotes included), escaped as System.Text.Json's JsonSerializer escapes a string by
/// default, without the reflection-based serializer: the compiler is a program il2native compiles (the self-compile), and a
/// reachable JsonSerializer brings its whole reflection machinery (converter factories over any type, member records and
/// reflection thunks for every constructed type's constructors and fields: the self-compile's r0 lowering imported 678,079
/// methods late and ran out of memory). JsonEncodedText uses the same default escaping; the serializer writes a lone surrogate
/// as U+FFFD where JsonEncodedText throws, so the text goes through UTF-8 first, which replaces it the same way (the same text as
/// the serializer's on 222,005 strings, lone surrogates included). A compiler source never calls JsonSerializer: use this.</summary>
internal static class JsonQuote
{
    public static string Of(string s) => "\"" + System.Text.Json.JsonEncodedText.Encode(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(s))).ToString() + "\"";
}
