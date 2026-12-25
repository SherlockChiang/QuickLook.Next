using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

namespace QuickLook.Next.RasterHost;

/// <summary>Measures one audio file from any place onwards. The calls block and must not overlap.</summary>
internal interface IAudioLevelReader : IDisposable
{
    /// <summary>Levels from shortly before the start.</summary>
    AudioLevels Seek(TimeSpan start, CancellationToken token);

    /// <summary>The levels that follow the last ones.</summary>
    AudioLevels ReadNext(CancellationToken token);
}

/// <summary>
/// Decodes an audio file with the Windows codecs and keeps only its loudness. Throws when Windows
/// cannot decode it, which includes the N editions without the Media Feature Pack.
/// </summary>
internal sealed class AudioWaveformReader : IAudioLevelReader
{
    private const uint AudioStream = unchecked((uint)MF_SOURCE_READER_CONSTANTS.MF_SOURCE_READER_FIRST_AUDIO_STREAM);
    private const uint AllStreams = unchecked((uint)MF_SOURCE_READER_CONSTANTS.MF_SOURCE_READER_ALL_STREAMS);
    private const int LevelsBeforeStart = 10 * AudioLevels.PerSecond;
    private const int LevelsPerRead = 20 * AudioLevels.PerSecond;

    private readonly SafeFileHandle _file;
    private readonly bool _started;
    private readonly IMFByteStream? _bytes;
    private readonly IMFSourceReader? _reader;
    private AudioLevelBuilder _levels = new(0);
    private long _next;
    private TimeSpan _decoded;
    private bool _ended;
    private int _channels;
    private int _rate;

    /// <summary>The source stays with the caller.</summary>
    public AudioWaveformReader(SafeFileHandle source, long length, string logicalName)
    {
        _file = WindowsHandleTransfer.ReopenReadOnlyFile(source, length);
        try
        {
            PInvoke.MFStartup(PInvoke.MF_VERSION, PInvoke.MFSTARTUP_LITE).ThrowOnFailure();
            _started = true;
            PInvoke.MFCreateMFByteStreamOnStream(new HandleComStream(_file, length), out _bytes).ThrowOnFailure();
            // Some formats are recognized by their extension only. This is a name, not a path to open.
            ((IMFAttributes)_bytes).SetString(PInvoke.MF_BYTESTREAM_ORIGIN_NAME, Path.GetFileName(logicalName));
            PInvoke.MFCreateSourceReaderFromByteStream(_bytes, null, out _reader).ThrowOnFailure();
            _reader.SetStreamSelection(AllStreams, false);
            _reader.SetStreamSelection(AudioStream, true);
            SelectPcm(_reader);
            ReadFormat(_reader);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Windows only estimates where a moment lies in an MP3 or FLAC file with a varying bit rate, and
    /// can be several seconds off. The player makes the same estimate, so the decoder must seek to
    /// exactly the same start and go on from there. Otherwise the picture would not match the sound.
    /// </summary>
    public AudioLevels Seek(TimeSpan start, CancellationToken token)
    {
        long level = (long)(start.TotalSeconds * AudioLevels.PerSecond);
        long first = Math.Max(0, level - LevelsBeforeStart);
        _levels = new AudioLevelBuilder(first);
        _next = level;
        if (start <= TimeSpan.Zero)
            return Read([], token);

        // Without a first sample, Windows ignores the position in a FLAC file and starts at the beginning.
        ReadSample();
        SetPosition(TimeSpan.FromSeconds((double)first / AudioLevels.PerSecond));
        DecodeUntil(level, token);
        byte[] before = _levels.Take((int)(level - first));
        _levels.Restart();
        SetPosition(start);
        return Read(before, token) with { First = first };
    }

    public AudioLevels ReadNext(CancellationToken token) => Read([], token);

    public void Dispose()
    {
        Release(_reader);
        Release(_bytes);
        if (_started)
            PInvoke.MFShutdown();
        _file.Dispose();
    }

    private AudioLevels Read(byte[] before, CancellationToken token)
    {
        long first = _next;
        DecodeUntil(first + LevelsPerRead, token);
        byte[] values = _ended ? _levels.TakeAll() : _levels.Take(LevelsPerRead);
        _next += values.Length;
        return new AudioLevels(first, [.. before, .. values], _ended);
    }

    private void DecodeUntil(long level, CancellationToken token)
    {
        TimeSpan end = TimeSpan.FromSeconds((double)level / AudioLevels.PerSecond);
        while (!_ended && _decoded < end)
        {
            token.ThrowIfCancellationRequested();
            ReadSample();
        }
    }

    private void SetPosition(TimeSpan position)
    {
        var target = new PROPVARIANT();
        target.Anonymous.Anonymous.vt = VARENUM.VT_I8;
        target.Anonymous.Anonymous.Anonymous.hVal = position.Ticks;
        _reader!.SetCurrentPosition(default(Guid), target);
        _decoded = TimeSpan.Zero;
        _ended = false;
    }

    private void ReadSample()
    {
        IMFSourceReader reader = _reader!;
        reader.ReadSample(AudioStream, 0, out _, out uint value, out long time, out IMFSample? sample);
        try
        {
            var flags = (MF_SOURCE_READER_FLAG)value;
            if (flags.HasFlag(MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ERROR))
                throw new InvalidDataException("The audio stream is damaged.");
            if (flags.HasFlag(MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED))
                ReadFormat(reader);
            _ended = flags.HasFlag(MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ENDOFSTREAM);
            if (sample is not null)
                Measure(sample, TimeSpan.FromTicks(time));
            else
                _decoded = TimeSpan.FromTicks(Math.Max(time, _decoded.Ticks));
        }
        finally
        {
            Release(sample);
        }
    }

    private unsafe void Measure(IMFSample sample, TimeSpan time)
    {
        sample.ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
        try
        {
            buffer.Lock(out byte* data, out _, out uint length);
            try
            {
                var samples = MemoryMarshal.Cast<byte, short>(new ReadOnlySpan<byte>(data, checked((int)length)));
                _levels.Add(time, samples, _channels, _rate);
                _decoded = time + TimeSpan.FromSeconds((double)(samples.Length / _channels) / _rate);
            }
            finally
            {
                buffer.Unlock();
            }
        }
        finally
        {
            Release(buffer);
        }
    }

    private static void SelectPcm(IMFSourceReader reader)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType type).ThrowOnFailure();
        try
        {
            type.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Audio);
            type.SetGUID(PInvoke.MF_MT_SUBTYPE, PInvoke.MFAudioFormat_PCM);
            type.SetUINT32(PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            reader.SetCurrentMediaType(AudioStream, type);
        }
        finally
        {
            Release(type);
        }
    }

    private void ReadFormat(IMFSourceReader reader)
    {
        reader.GetCurrentMediaType(AudioStream, out IMFMediaType type);
        try
        {
            type.GetUINT32(PInvoke.MF_MT_AUDIO_NUM_CHANNELS, out uint channels);
            type.GetUINT32(PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, out uint rate);
            if (channels is 0 or > 64 || rate is < 1_000 or > 1_000_000)
                throw new InvalidDataException($"Unexpected audio format: {channels} channels, {rate} Hz.");
            _channels = (int)channels;
            _rate = (int)rate;
        }
        finally
        {
            Release(type);
        }
    }

    // A long file has several hundred thousand samples; waiting for the finalizer would keep them all.
    private static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
            Marshal.ReleaseComObject(comObject);
    }
}
