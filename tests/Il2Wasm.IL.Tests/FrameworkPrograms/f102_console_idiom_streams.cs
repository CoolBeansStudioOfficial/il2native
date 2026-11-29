// idiom: any (on when the proof holds: docs/SIZE-HELLO.md section 8)
// StreamWriters of the program's own over the stock UTF-8 encodings (Encoding.UTF8 with its byte order mark, a writer
// of the default encoding), next to the console's: the idiom still holds, and everything the stock Flush does around
// the transcoding is kept: the preamble written once and first, the chunks the stream sees, the stream's Flush, the
// bytes lost to a stream that throws, a writer disposed (ObjectDisposedException), the held surrogate and its state.
using System;
using System.IO;
using System.Text;

sealed class Recording : Stream
{
    public readonly MemoryStream Data = new();
    public readonly StringBuilder Calls = new();
    public bool FailWrite, FailFlush;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { Calls.Append("F "); if (FailFlush) throw new IOException("flush failed"); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) { Write(new ReadOnlySpan<byte>(buffer, offset, count)); }
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Calls.Append("W").Append(buffer.Length).Append(' ');
        if (FailWrite) throw new IOException("write failed");
        Data.Write(buffer);
    }
}

static class Program
{
    static void Main()
    {
        Console.WriteLine("console first");

        // the byte order mark, once, ahead of the first bytes; a high surrogate held, then a low one
        var r = new Recording();
        using (var w = new StreamWriter(r, Encoding.UTF8))
        {
            w.Write("hé\uD83D");
            w.Flush();
            w.Write("\uDE00");
            w.Write('\uD83D');
            w.Write('\uDE00');
        }
        Console.WriteLine(BitConverter.ToString(r.Data.ToArray()));
        Console.WriteLine(r.Calls);

        // the default encoding: no mark; the chunks a buffer of 128 chars (the least) makes, and a held high surrogate at its edge
        r = new Recording();
        var small = new StreamWriter(r, Encoding.Default, 1);
        small.Write(new string('a', 127) + "\uD83D");
        small.Write("\uDE00" + new string('b', 200) + "\uD83D");
        small.Write('\uDE00');
        small.Flush();
        Console.WriteLine(BitConverter.ToString(r.Data.ToArray()).Length + " " + r.Calls);

        // AutoFlush: each write is flushed, with the stream
        r = new Recording();
        var auto = new StreamWriter(r) { AutoFlush = true };
        auto.Write("ab"); auto.Write('\uD83D'); auto.Write('\uDE00'); auto.Write("\n");
        Console.WriteLine(BitConverter.ToString(r.Data.ToArray()) + " " + r.Calls);

        // a stream that throws: the chars are gone, as with the stock Flush; the next flush has nothing to write
        r = new Recording { FailWrite = true };
        var bad = new StreamWriter(r);
        bad.Write("lost");
        try { bad.Flush(); } catch (IOException e) { Console.WriteLine("IOException " + e.Message); }
        r.FailWrite = false;
        bad.Flush();
        Console.WriteLine(BitConverter.ToString(r.Data.ToArray()) + " " + r.Calls);
        r = new Recording { FailFlush = true };
        bad = new StreamWriter(r);
        bad.Write("kept");
        try { bad.Flush(); } catch (IOException e) { Console.WriteLine("IOException " + e.Message); }
        Console.WriteLine(BitConverter.ToString(r.Data.ToArray()));

        // a writer disposed: its flush, and its writes, throw
        var closed = new StreamWriter(new MemoryStream());
        closed.Write("x");
        closed.Dispose();
        try { closed.Flush(); } catch (ObjectDisposedException e) { Console.WriteLine(e.GetType().Name + ": " + e.Message + " / " + e.ObjectName); }
        try { closed.Write("a longer text than four chars"); } catch (ObjectDisposedException e) { Console.WriteLine(e.GetType().Name + ": " + e.Message); }
        try { closed.Write('c'); closed.Flush(); } catch (ObjectDisposedException e) { Console.WriteLine(e.GetType().Name); }

        // a writer that keeps a surrogate unflushed at its disposal: the dispose flushes the encoder, the mark is lost
        var ms = new MemoryStream();
        var last = new StreamWriter(ms, Encoding.UTF8, 128, leaveOpen: true);
        last.Write("end\uD83D");
        last.Dispose();
        Console.WriteLine(BitConverter.ToString(ms.ToArray()));
        Console.WriteLine("console last");
    }
}
