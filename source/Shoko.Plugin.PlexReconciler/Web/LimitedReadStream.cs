namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>Thrown by <see cref="LimitedReadStream"/> when the wrapped stream holds more than the allowed bytes.</summary>
internal sealed class BodyTooLargeException(long limit) : IOException($"The request body is larger than {limit} bytes.");

/// <summary>
/// Read-only view of a request body that fails with <see cref="BodyTooLargeException"/> once more than
/// <paramref name="limit"/> bytes were read. It bounds a body sent without a <c>Content-Length</c> and gives the
/// caller an exception type to catch, whatever parser sits on top.
/// </summary>
internal sealed class LimitedReadStream(Stream inner, long limit) : Stream
{
    private long _read;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    private int Count(int read)
    {
        _read += read;
        return _read > limit ? throw new BodyTooLargeException(limit) : read;
    }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
