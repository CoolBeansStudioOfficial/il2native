// Stream's ReadAsync and WriteAsync take the stream's own BeginRead/EndRead (BeginWrite/EndWrite) when it overrides them, and
// the Read/Write shortcut when it does not (Stream.HasOverriddenBeginEndRead, answered from the receiver's exact type).
using System;
using System.IO;
using System.Threading.Tasks;

sealed class PlainStream : Stream
{
    public int Reads, Writes;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) { Reads++; buffer[offset] = 9; return 3; }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => Writes += count;
}

sealed class ApmResult(object state) : IAsyncResult
{
    public object AsyncState => state;
    public System.Threading.WaitHandle AsyncWaitHandle => throw new NotSupportedException();
    public bool CompletedSynchronously => true;
    public bool IsCompleted => true;
}

sealed class ReadOverride : Stream
{
    public int Begins;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Read is not used");
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public int Written;
    public override void Write(byte[] buffer, int offset, int count) => Written += count;
    public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback callback, object state)
    {
        Begins++;
        var r = new ApmResult(state);
        callback?.Invoke(r);
        return r;
    }
    public override int EndRead(IAsyncResult result) => 42;
}

// only EndWrite overridden: the pair counts as overridden, as the CLR's check does
sealed class WriteOverride : Stream
{
    public int Ends;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Write is not used");
    public override IAsyncResult BeginWrite(byte[] buffer, int offset, int count, AsyncCallback callback, object state)
    {
        var r = new ApmResult(state);
        callback?.Invoke(r);
        return r;
    }
    public override void EndWrite(IAsyncResult result) => Ends++;
}

static class Program
{
    static void Main()
    {
        var buffer = new byte[4];
        var plain = new PlainStream();
        Console.WriteLine(plain.ReadAsync(buffer, 0, 4).GetAwaiter().GetResult() + " " + buffer[0] + " reads " + plain.Reads);
        plain.WriteAsync(buffer, 0, 2).GetAwaiter().GetResult();
        Console.WriteLine("plain wrote " + plain.Writes);

        var custom = new ReadOverride();
        Console.WriteLine(custom.ReadAsync(buffer, 0, 1).GetAwaiter().GetResult() + " begins " + custom.Begins);
        custom.WriteAsync(buffer, 0, 3).GetAwaiter().GetResult();
        Console.WriteLine("custom wrote " + custom.Written);

        var w = new WriteOverride();
        w.WriteAsync(buffer, 0, 1).GetAwaiter().GetResult();
        Console.WriteLine("ends " + w.Ends);

        var ms = new MemoryStream(new byte[] { 5, 6, 7 });
        Console.WriteLine(ms.ReadAsync(buffer, 0, 3).GetAwaiter().GetResult() + " " + buffer[2]);
    }
}
