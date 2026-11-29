// il2wasm: StreamWriter.Flush(bool, bool) for a program whose every StreamWriter encodes with the stock UTF-8 encoding
// (its replacement fallback). The compiler's console idiom (IL/Lower/ConsoleIdiom.cs) makes this the body of that
// private method when the whole program's facts prove the shape; nothing else calls it. docs/SIZE-HELLO.md section 8.

using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace Il2Wasm.Runtime
{
    internal static unsafe class Utf8StreamWriter
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_stream")] static extern ref Stream StreamOf(StreamWriter w);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_encoding")] static extern ref Encoding EncodingOf(StreamWriter w);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_encoder")] static extern ref Encoder EncoderOf(StreamWriter w);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_byteBuffer")] static extern ref byte[]? ByteBufferOf(StreamWriter w);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_charBuffer")] static extern ref char[] CharBufferOf(StreamWriter w);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_charPos")] static extern ref int CharPosOf(StreamWriter w);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_haveWrittenPreamble")] static extern ref bool HaveWrittenPreambleOf(StreamWriter w);
        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ThrowIfDisposed")] static extern void ThrowIfDisposed(StreamWriter w);

        /// <summary>StreamWriter.Flush(flushStream, flushEncoder) as upstream has it, with the encoder's work done here:
        /// the same checks, the preamble, the bytes of the buffered chars written to the stream, the stream flushed. A
        /// high surrogate that ends the chars (and is not the last of the writer's life, flushEncoder false) is kept in
        /// the encoder's own state, EncoderNLS._charLeftOver, as the stock encoder keeps it.</summary>
        public static void Flush(StreamWriter w, bool flushStream, bool flushEncoder)
        {
            ThrowIfDisposed(w);
            ref int charPos = ref CharPosOf(w);
            if (charPos == 0 && !flushStream && !flushEncoder) return;

            Stream stream = StreamOf(w);
            ref bool wrotePreamble = ref HaveWrittenPreambleOf(w);
            if (!wrotePreamble)
            {
                wrotePreamble = true;
                ReadOnlySpan<byte> preamble = EncodingOf(w).Preamble;
                if (preamble.Length > 0) stream.Write(preamble);
            }

            char[] chars = CharBufferOf(w);
            int n = charPos;
            scoped Span<byte> bytes;
            byte[]? kept = ByteBufferOf(w);
            if (kept is not null) bytes = kept;
            else
            {
                // (UTF-8's largest: three bytes for each char, and one more char's for the one the encoder holds)
                bytes = (uint)((n + 1) * 3) <= 1024 ? stackalloc byte[1024] : (ByteBufferOf(w) = new byte[(chars.Length + 1) * 3]);
            }

            int count = Encode(chars, n, bytes, ref ((EncoderNLS)EncoderOf(w))._charLeftOver, flushEncoder);
            charPos = 0;
            if (count > 0) stream.Write(bytes.Slice(0, count));
            if (flushStream) stream.Flush();
        }

        /// <summary>The UTF-8 of chars[0..n] after the high surrogate the last call held (left), into dst: a lone
        /// surrogate is U+FFFD (EF BF BD), as the encoder's replacement fallback has it; a high surrogate at the end is
        /// held in left, or replaced when flush is set.</summary>
        static int Encode(char[] chars, int n, Span<byte> dst, ref char left, bool flush)
        {
            int o = 0, i = 0;
            char pending = left;
            left = '\0';
            if (pending != '\0')
            {
                if (n == 0)
                {
                    if (!flush) { left = pending; return 0; }
                    return Replacement(dst, 0);
                }
                if (char.IsLowSurrogate(chars[0])) { o = Pair(dst, o, pending, chars[0]); i = 1; }
                else o = Replacement(dst, o);
            }
            for (; i < n; i++)
            {
                char c = chars[i];
                if (c < 0x80) dst[o++] = (byte)c;
                else if (c < 0x800)
                {
                    dst[o++] = (byte)(0xC0 | (c >> 6));
                    dst[o++] = (byte)(0x80 | (c & 0x3F));
                }
                else if (!char.IsSurrogate(c))
                {
                    dst[o++] = (byte)(0xE0 | (c >> 12));
                    dst[o++] = (byte)(0x80 | ((c >> 6) & 0x3F));
                    dst[o++] = (byte)(0x80 | (c & 0x3F));
                }
                else if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < n)
                    {
                        if (char.IsLowSurrogate(chars[i + 1])) { o = Pair(dst, o, c, chars[i + 1]); i++; }
                        else o = Replacement(dst, o);
                    }
                    else if (flush) o = Replacement(dst, o);
                    else left = c;
                }
                else o = Replacement(dst, o);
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
