namespace MeowQuery.Cli;

/// <summary>Passes reads through and calls <paramref name="onEof"/> once at end of input, or when the pipe breaks. The SDK
/// neither cancels a running call nor ends the process when stdin closes (spike S1).</summary>
internal sealed class EofSignalStream(Stream inner, Action onEof) : Stream
{
    private int _signalled;

    public override int Read(byte[] buffer, int offset, int count)
    {
        try { return Seen(inner.Read(buffer, offset, count), count); }
        catch (IOException) { return Seen(0, 1); }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try { return Seen(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false), buffer.Length); }
        catch (IOException) { return Seen(0, 1); }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Seen(int read, int asked)
    {
        if (read == 0 && asked > 0 && Interlocked.Exchange(ref _signalled, 1) == 0) onEof();
        return read;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
