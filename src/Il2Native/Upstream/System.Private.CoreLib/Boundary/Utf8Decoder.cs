// il2native: UTF8Encoding's byte-to-char workhorses (GetCharCountCommon, GetCharsCommon) for a UTF8Encoding whose decoder
// fallback is the replacement "�" its constructor gives it. The compiler's UTF-8 decoder idiom (IL/Lower/ConsoleIdiom.cs)
// calls these in place of the encoding's own when the whole program's facts prove every UTF8Encoding has that fallback;
// nothing else calls them. docs/SIZE-HELLO.md section 8.

using System;
using System.Buffers;
using System.Text;
using System.Text.Unicode;

namespace Il2Native.Runtime
{
    internal static unsafe class Utf8Decoder
    {
        /// <summary>UTF8Encoding.GetCharCountCommon: the chars the bytes decode to, each invalid subsequence (Rune.DecodeFromUtf8's
        /// maximal subpart, an incomplete one at the end included) one U+FFFD, as the replacement fallback counts it.</summary>
        public static int GetCharCount(UTF8Encoding encoding, byte* pBytes, int byteCount)
        {
            byte* pInvalid = Utf8Utility.GetPointerToFirstInvalidByte(pBytes, byteCount, out int adjustment, out _);
            int valid = (int)(pInvalid - pBytes);
            int total = valid + adjustment;
            var rest = new ReadOnlySpan<byte>(pInvalid, byteCount - valid);
            while (!rest.IsEmpty)
            {
                total += Rune.DecodeFromUtf8(rest, out Rune rune, out int consumed) == OperationStatus.Done ? rune.Utf16SequenceLength : 1;
                rest = rest.Slice(consumed);
            }
            return total;
        }

        /// <summary>UTF8Encoding.GetCharsCommon: the bytes decoded into the chars with each invalid subsequence one U+FFFD
        /// (UTF8Encoding's own replacement path, Utf8.ToUtf16); the chars written. A destination too small is the stock
        /// ArgumentException (Encoding.ThrowCharsOverflow's message), after the chars that fit, or -1 when the caller asks
        /// for no throw.</summary>
        public static int GetChars(UTF8Encoding encoding, byte* pBytes, int byteCount, char* pChars, int charCount, bool throwForDestinationOverflow)
        {
            Utf8.ToUtf16(new ReadOnlySpan<byte>(pBytes, byteCount), new Span<char>(pChars, charCount), out int bytesRead, out int charsWritten, replaceInvalidSequences: true, isFinalBlock: true);
            if (bytesRead == byteCount) return charsWritten;
            if (!throwForDestinationOverflow) return -1;
            throw new ArgumentException(SR.Format(SR.Argument_EncodingConversionOverflowChars, "65001", "System.Text.DecoderReplacementFallback"), "chars");
        }
    }
}
