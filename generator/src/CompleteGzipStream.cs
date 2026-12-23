using System.Buffers.Binary;
using System.IO.Compression;

namespace CivicPacks.Foreign;

internal sealed class CompleteGzipStream : Stream
{
    private readonly GZipStream _inner;
    private readonly uint _expected;
    private uint _read;

    public CompleteGzipStream(string path)
    {
        var file = File.OpenRead(path);
        Span<byte> trailer = stackalloc byte[4];
        file.Seek(-trailer.Length, SeekOrigin.End);
        file.ReadExactly(trailer);
        _expected = BinaryPrimitives.ReadUInt32LittleEndian(trailer);
        file.Position = 0;
        _inner = new GZipStream(file, CompressionMode.Decompress);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var count = _inner.Read(buffer);
        _read = unchecked(_read + (uint)count);
        if (count == 0 && buffer.Length > 0 && _read != _expected) throw new InvalidDataException("The gzip archive is cut short");
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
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
}
