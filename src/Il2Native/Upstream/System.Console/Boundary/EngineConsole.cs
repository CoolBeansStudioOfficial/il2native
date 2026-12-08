using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using Il2Native.Runtime;

namespace System
{
    /// <summary>
    /// The console's runtime boundary (SPEC 10: Console output goes to the platform's write import). Console.Out and
    /// Console.Error are made here (manifest edits of Console.Out's and Console.Error's EnsureInitialized).
    ///
    /// <para>Stock .NET's writer is a StreamWriter (AutoFlush, the console's encoding without its preamble) over the browser
    /// console stream, whose UTF-8 bytes the platform decodes back to text. When that encoding can only be a UTF-8 with
    /// the replacement fallback (every encoding the program makes is UTF-8's, none throws, and nothing sets an
    /// EncoderFallback: <see cref="PlainUtf8"/>, which the compiler's console idiom proves), encoding and decoding give
    /// back the text written with each lone surrogate as U+FFFD, and a high surrogate at the end of a write held until the
    /// next write or an explicit flush. <see cref="EngineTextWriter"/> writes that text to the platform as UTF-16, with
    /// the StreamWriter's own surface (its argument checks, its flush and dispose); it has nothing to encode or buffer,
    /// and no stream, handle or error path under it. Otherwise the stock writer is made, exactly as Console.cs makes it.</para>
    /// </summary>
    internal static class Il2NativeConsole
    {
        private const int WriteBufferSize = 256;

        /// <summary>Console.Out's writer (Console.cs: CreateOutputWriter(ConsolePal.OpenStandardOutput())).</summary>
        public static TextWriter CreateOut() =>
            PlainUtf8() ? TextWriter.Synchronized(new EngineTextWriter(Console.OutputEncoding)) : CreateOutputWriter(ConsolePal.OpenStandardOutput());

        /// <summary>Console.Error's writer (Console.cs: CreateOutputWriter(ConsolePal.OpenStandardError())).</summary>
        public static TextWriter CreateError() =>
            PlainUtf8() ? TextWriter.Synchronized(new EngineTextWriter(Console.OutputEncoding)) : CreateOutputWriter(ConsolePal.OpenStandardError());

        /// <summary>Console.cs's CreateOutputWriter, as it is.</summary>
        private static TextWriter CreateOutputWriter(Stream outputStream) =>
            outputStream == Stream.Null ?
                TextWriter.Null :
                TextWriter.Synchronized(new StreamWriter(
                    stream: outputStream,
                    encoding: Console.OutputEncoding.RemovePreamble(),
                    bufferSize: WriteBufferSize,
                    leaveOpen: true)
                    {
                        AutoFlush = true
                    });

        /// <summary>Whether every encoding the console can have is a UTF-8 with the replacement fallback. False here (a
        /// static nothing writes: not a constant body, which the importer would fold before the idiom sees the call); the
        /// compiler's console idiom (IL/Lower/ConsoleIdiom.cs) puts true in place of the call when the program's facts
        /// prove it (IL2NATIVE_NO_CONSOLE_TEXT=1: never).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool PlainUtf8() => s_plainUtf8;

        private static readonly bool s_plainUtf8;
    }

    /// <summary>The console's writer when its encoding is a plain UTF-8 (<see cref="Il2NativeConsole"/>): the text a
    /// StreamWriter with AutoFlush would give the platform through that encoding, written as UTF-16. Its state is the
    /// encoder's: a high surrogate written last and not yet paired. Each write ends as AutoFlush's does (the encoder not
    /// flushed: the high surrogate is held); Flush, Close and Dispose flush it, as StreamWriter's Flush(true, true) does
    /// (one U+FFFD). The writer is never closed: the console's StreamWriter leaves its stream open, so its Dispose only
    /// flushes and it writes on after it.</summary>
    internal sealed unsafe class EngineTextWriter : TextWriter
    {
        private readonly Encoding _outputEncoding;
        private Encoding? _encoding;
        private char _high;

        /// <summary>The console's output encoding when the writer is made; its Encoding is that encoding without its
        /// preamble, as the console's StreamWriter is given, made the first time it is read (a program that never reads it
        /// keeps no preamble code).</summary>
        public EngineTextWriter(Encoding outputEncoding) : base(null) => _outputEncoding = outputEncoding;

        public override Encoding Encoding => _encoding ??= _outputEncoding.RemovePreamble();

        /// <summary>The chars, as the UTF-8 encoder with the replacement fallback turns them into bytes and the platform's
        /// decoder turns those back: a pair stays, a lone surrogate is U+FFFD, a high surrogate at the end is held unless
        /// <paramref name="flush"/>.</summary>
        private void Put(ReadOnlySpan<char> chars, bool flush)
        {
            const int Chunk = 128;
            char* outBuf = stackalloc char[Chunk + 2];
            int n = 0;
            int i = 0;
            char high = _high;
            _high = '\0';
            while (true)
            {
                if (n >= Chunk) { Emit(outBuf, n); n = 0; }
                if (high != '\0')
                {
                    if (i == chars.Length)
                    {
                        if (flush) outBuf[n++] = '�';
                        else _high = high;
                        break;
                    }
                    char low = chars[i];
                    if (char.IsLowSurrogate(low)) { outBuf[n++] = high; outBuf[n++] = low; i++; }
                    else outBuf[n++] = '�';
                    high = '\0';
                    continue;
                }
                if (i == chars.Length) break;
                char c = chars[i++];
                if (char.IsHighSurrogate(c)) high = c;
                else outBuf[n++] = char.IsLowSurrogate(c) ? '�' : c;
            }
            Emit(outBuf, n);
        }

        private static void Emit(char* p, int n)
        {
            if (n > 0) Platform.Write((int)p, n);
        }

        public override void Write(char value) => Put(new ReadOnlySpan<char>(in value), false);

        public override void Write(char[]? buffer) => Put(buffer, false);

        public override void Write(char[] buffer, int index, int count)
        {
            // (StreamWriter's checks, their parameter names and message)
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (buffer.Length - index < count)
            {
                throw new ArgumentException(SR.Argument_InvalidOffLen);
            }
            Put(buffer.AsSpan(index, count), false);
        }

        public override void Write(ReadOnlySpan<char> buffer) => Put(buffer, false);

        public override void Write(string? value) => Put(value, false);

        public override void WriteLine(string? value) => WriteLine(value.AsSpan());

        public override void WriteLine(ReadOnlySpan<char> buffer)
        {
            // (one write of the text and the new line, as StreamWriter's WriteSpan with appendNewLine)
            Put(buffer, false);
            Put(CoreNewLine, false);
        }

        // (StreamWriter's formatting overloads: the format with the current culture, then one write; its null checks of a
        // params array, whose parameter names are not TextWriter's)
        public override void Write([System.Diagnostics.CodeAnalysis.StringSyntax(System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.CompositeFormat)] string format, params object?[] arg)
        {
            if (arg == null)
            {
                throw new ArgumentNullException(format is null ? nameof(format) : nameof(arg));
            }
            Write(string.Format((IFormatProvider?)null, format, arg));
        }

        public override void WriteLine([System.Diagnostics.CodeAnalysis.StringSyntax(System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.CompositeFormat)] string format, params object?[] arg)
        {
            ArgumentNullException.ThrowIfNull(arg);
            WriteLine(string.Format((IFormatProvider?)null, format, arg));
        }

        public override void Flush() => Put(default, true);

        protected override void Dispose(bool disposing)
        {
            // (the console's StreamWriter leaves its stream open: its Dispose flushes, encoder too, and nothing closes)
            if (disposing) Put(default, true);
        }
    }
}
