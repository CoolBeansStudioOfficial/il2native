// il2wasm: Encoder.GetBytes(ReadOnlySpan<char>, Span<byte>, bool) for an EncoderNLS over the stock UTF-8 encoding (its
// replacement fallback). The compiler's console idiom (IL/Lower/ConsoleIdiom.cs) calls this in place of the encoder's own
// when the whole program's facts prove that is the only encoder there is; nothing else calls it. docs/SIZE-HELLO.md section 8.

using System;
using System.Text;

namespace Il2Wasm.Runtime
{
    internal static class Utf8Encoder
    {
        /// <summary>What EncoderNLS.GetBytes(chars, bytes, flush) writes for UTF-8 with the replacement fallback: the high
        /// surrogate the last call held (EncoderNLS._charLeftOver) goes first; a lone surrogate is U+FFFD (EF BF BD); a high
        /// surrogate that ends the chars is held again, or replaced when flush is set. The bytes written are returned. A
        /// destination too small for them is the stock ArgumentException (with its message), nothing written.</summary>
        public static int GetBytes(Encoder encoder, ReadOnlySpan<char> chars, Span<byte> bytes, bool flush)
        {
            ref char left = ref ((EncoderNLS)encoder)._charLeftOver;
            if (bytes.Length < (long)(chars.Length + 1) * 3 && Count(chars, left, flush) > bytes.Length)
                throw new ArgumentException(SR.Argument_EncodingConversionOverflowBytes.Replace("{0}", "65001").Replace("{1}", "System.Text.EncoderReplacementFallback"), "bytes");
            int o = 0, i = 0, n = chars.Length;
            char pending = left;
            left = '\0';
            if (pending != '\0')
            {
                if (n == 0)
                {
                    if (!flush) { left = pending; return 0; }
                    return Replacement(bytes, 0);
                }
                if (char.IsLowSurrogate(chars[0])) { o = Pair(bytes, o, pending, chars[0]); i = 1; }
                else o = Replacement(bytes, o);
            }
            for (; i < n; i++)
            {
                char c = chars[i];
                if (c < 0x80) bytes[o++] = (byte)c;
                else if (c < 0x800)
                {
                    bytes[o++] = (byte)(0xC0 | (c >> 6));
                    bytes[o++] = (byte)(0x80 | (c & 0x3F));
                }
                else if (!char.IsSurrogate(c))
                {
                    bytes[o++] = (byte)(0xE0 | (c >> 12));
                    bytes[o++] = (byte)(0x80 | ((c >> 6) & 0x3F));
                    bytes[o++] = (byte)(0x80 | (c & 0x3F));
                }
                else if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < n)
                    {
                        if (char.IsLowSurrogate(chars[i + 1])) { o = Pair(bytes, o, c, chars[i + 1]); i++; }
                        else o = Replacement(bytes, o);
                    }
                    else if (flush) o = Replacement(bytes, o);
                    else left = c;
                }
                else o = Replacement(bytes, o);
            }
            return o;
        }

        /// <summary>The number of bytes GetBytes writes (the same walk, without writing).</summary>
        static int Count(ReadOnlySpan<char> chars, char pending, bool flush)
        {
            int o = 0, i = 0, n = chars.Length;
            if (pending != '\0')
            {
                if (n == 0) return flush ? 3 : 0;
                if (char.IsLowSurrogate(chars[0])) { o = 4; i = 1; }
                else o = 3;
            }
            for (; i < n; i++)
            {
                char c = chars[i];
                if (c < 0x80) o += 1;
                else if (c < 0x800) o += 2;
                else if (!char.IsSurrogate(c)) o += 3;
                else if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < n)
                    {
                        if (char.IsLowSurrogate(chars[i + 1])) { o += 4; i++; }
                        else o += 3;
                    }
                    else if (flush) o += 3;
                }
                else o += 3;
            }
            return o;
        }

        static int Pair(Span<byte> dst, int o, char high, char low)
        {
            int cp = 0x10000 + ((high - 0xD800) << 10) + (low - 0xDC00);
            dst[o++] = (byte)(0xF0 | (cp >> 18));
            dst[o++] = (byte)(0x80 | ((cp >> 12) & 0x3F));
            dst[o++] = (byte)(0x80 | ((cp >> 6) & 0x3F));
            dst[o++] = (byte)(0x80 | (cp & 0x3F));
            return o;
        }

        static int Replacement(Span<byte> dst, int o)
        {
            dst[o++] = 0xEF; dst[o++] = 0xBF; dst[o++] = 0xBD;
            return o;
        }
    }
}
