using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

/// <summary>
/// The JPEG that a camera stored inside its RAW file. Rust finds it; this process only decodes that
/// byte range with the ordinary Windows JPEG decoder and never develops the sensor data.
/// </summary>
internal sealed record CameraRawPreview(long Offset, long Length, int Width, int Height, int Orientation)
{
    private sealed record Envelope
    {
        public CameraRawPreview? EmbeddedPreview { get; init; }
    }

    /// <summary>Null when the file holds no usable preview or the native library cannot tell.</summary>
    public static CameraRawPreview? Locate(
        SafeFileHandle source, long sourceLength, string logicalName, CancellationToken token)
    {
        if (!NativeImageDecoder.SupportsHandleImageMetadata)
            return null;
        var (status, envelope) = NativeImageMetadataReader.TryReadHandle<Envelope>(
            source, sourceLength, logicalName, token);
        return status == NativeAbi.StatusOk && envelope?.EmbeddedPreview is { } preview
            && preview.IsValid(sourceLength)
            ? preview
            : null;
    }

    internal bool IsValid(long sourceLength)
        => Offset > 0 && Length > 0 && Offset <= sourceLength - Length
            && Width > 0 && Height > 0 && Orientation is >= 1 and <= 8;

    /// <summary>A read-only, seekable view of only this preview. Disposing it closes the file.</summary>
    public Stream Open(FileStream file) => new Segment(file, Offset, Length);

    private sealed class Segment(FileStream file, long start, long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _position;
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                _position = value;
            }
        }

        public override int Read(Span<byte> buffer)
        {
            long remaining = length - _position;
            if (remaining <= 0 || buffer.IsEmpty)
                return 0;
            file.Position = start + _position;
            int read = file.Read(buffer[..(int)Math.Min(buffer.Length, remaining)]);
            _position += read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override long Seek(long offset, SeekOrigin origin)
            => Position = checked(offset + origin switch
            {
                SeekOrigin.Begin => 0,
                SeekOrigin.Current => _position,
                _ => length,
            });

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                file.Dispose();
            base.Dispose(disposing);
        }
    }
}
