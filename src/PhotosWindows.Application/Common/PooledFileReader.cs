using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace PhotosWindows.Application.Common;

/// <summary>
/// Reads a file through a buffer that the next file uses again. A FileStream asks for a new one each time: 64 KB for each
/// photo were half of the memory an import asked for.
/// </summary>
public sealed class PooledFileReader : Stream
{
    private const int BufferSize = 64 * 1024;
    private readonly SafeFileHandle _file;
    private byte[] _buffer;
    private long _bufferStart;
    private int _count, _at;

    public PooledFileReader(string path)
    {
        _file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        try
        {
            Length = RandomAccess.GetLength(_file);
        }
        catch
        {
            _file.Dispose();
            throw;
        }

        _buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
    }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length { get; }

    public override long Position
    {
        get => _bufferStart + _at;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            var inBuffer = value - _bufferStart;
            if (inBuffer >= 0 && inBuffer <= _count) _at = (int)inBuffer;
            else (_bufferStart, _count, _at) = (value, 0, 0);
        }
    }

    public override int ReadByte() => _at < _count || Fill() ? _buffer[_at++] : -1;

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_file.IsClosed, this);
        if (buffer.IsEmpty) return 0;
        if (_at == _count)
        {
            // What does not fit in the buffer goes straight to where it is wanted.
            if (buffer.Length >= BufferSize)
            {
                var read = RandomAccess.Read(_file, buffer, Position);
                Position += read;
                return read;
            }

            if (!Fill()) return 0;
        }

        var count = Math.Min(buffer.Length, _count - _at);
        _buffer.AsSpan(_at, count).CopyTo(buffer);
        _at += count;
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = offset + origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => Position, _ => Length };
        if (target < 0) throw new IOException("Before the beginning of the file.");
        return Position = target;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_file.IsClosed)
        {
            _file.Dispose();
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
            (_bufferStart, _count, _at) = (Position, 0, 0);
        }

        base.Dispose(disposing);
    }

    private bool Fill()
    {
        ObjectDisposedException.ThrowIf(_file.IsClosed, this);
        (_bufferStart, _at, _count) = (Position, 0, 0);
        _count = RandomAccess.Read(_file, _buffer.AsSpan(0, BufferSize), _bufferStart);
        return _count > 0;
    }
}
