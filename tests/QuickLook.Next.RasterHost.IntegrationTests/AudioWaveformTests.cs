using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;
using QuickLook.Next.RasterHost;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

/// <summary>Windows Server and the N editions come without Media Foundation.</summary>
internal sealed class MediaFoundationFactAttribute : FactAttribute
{
    public MediaFoundationFactAttribute()
    {
        if (!NativeLibrary.TryLoad("mfplat.dll", out _) || !NativeLibrary.TryLoad("mfreadwrite.dll", out _))
            Skip = "Media Foundation is not installed.";
    }
}

public sealed class AudioWaveformTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"quicklook-next-audio-{Guid.NewGuid():N}.wav");
    private readonly List<PreviewAudioWaveformReady> _replies = [];

    public void Dispose() => File.Delete(_path);

    [Fact]
    public void LevelsFollowTheClockWhateverTheBlocksAre()
    {
        foreach (var (rate, channels) in new[] { (44_100, 2), (8_000, 1), (11_025, 6) })
        {
            var builder = new AudioLevelBuilder(0);
            int frames = 3 * rate;
            // Every second is louder than the one before.
            short[] samples = Enumerable.Range(0, frames * channels)
                .Select(i => (short)((i / channels / rate + 1) * 8_000)).ToArray();
            for (int start = 0; start < frames; start += 777)
            {
                int length = Math.Min(777, frames - start);
                builder.Add(TimeSpan.FromSeconds((double)start / rate), samples.AsSpan(start * channels, length * channels), channels, rate);
            }
            byte[] levels = builder.TakeAll();
            Assert.Equal(3 * AudioLevels.PerSecond, levels.Length);
            for (int i = 0; i < levels.Length; i++)
                Assert.Equal((i / AudioLevels.PerSecond + 1) * 8_000 / 32_768.0, AudioLevels.Decode(levels[i]), 0.02);
        }
    }

    [Fact]
    public void GapsRepeatTheLastLevelAndOnlyTheAskedRangeIsKept()
    {
        var builder = new AudioLevelBuilder(40);
        short[] second = Enumerable.Repeat((short)16_384, 1_000).ToArray();
        builder.Add(TimeSpan.FromSeconds(-0.5), second, 1, 1_000);
        builder.Add(TimeSpan.FromSeconds(0.5), second, 1, 1_000);
        builder.Add(TimeSpan.FromSeconds(5_000), second, 1, 1_000);
        byte[] levels = builder.Take(30);
        Assert.All(levels, level => Assert.Equal(AudioLevels.Encode(0.5), level));

        builder.Add(TimeSpan.FromSeconds(1.75), new short[1_000], 1, 1_000);
        builder.Restart();
        Assert.Empty(builder.TakeAll());
        builder.Add(TimeSpan.FromSeconds(2), new short[1_000], 1, 1_000);
        levels = builder.Take(20);
        Assert.All(levels[..10], level => Assert.Equal(AudioLevels.Encode(0.5), level));
        Assert.All(levels[10..], level => Assert.Equal(0, level));
    }

    [MediaFoundationFact]
    public void ReadsDifferentFormatsFromAnyPlaceToTheEnd()
    {
        foreach (var (rate, bits, channels) in new[] { (44_100, 16, 2), (48_000, 24, 1), (22_050, 8, 1) })
        {
            WriteWave(50, rate, bits, channels);
            using AudioWaveformReader reader = CreateReader();
            AudioLevels levels = reader.Seek(TimeSpan.Zero, CancellationToken.None);
            Assert.False(levels.Ended);
            AssertPart(levels, 0, 20);
            AssertPart(reader.ReadNext(CancellationToken.None), 20, 40);
            levels = reader.ReadNext(CancellationToken.None);
            Assert.True(levels.Ended);
            AssertPart(levels, 40, 50);

            // Ten seconds before the place and twenty behind it; then it goes on from there.
            AssertPart(reader.Seek(TimeSpan.FromSeconds(24.6), CancellationToken.None), 14.6, 44.6);
            AssertPart(reader.ReadNext(CancellationToken.None), 44.6, 50);
            AssertPart(reader.Seek(TimeSpan.FromSeconds(3), CancellationToken.None), 0, 23);
        }
    }

    [MediaFoundationFact]
    public void DamagedAndCanceledFilesHaveNoLevels()
    {
        WriteWave(2, 44_100, 16, 2);
        using (AudioWaveformReader reader = CreateReader())
        {
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => reader.Seek(TimeSpan.Zero, canceled.Token));
        }
        File.WriteAllBytes(_path, "not a sound"u8.ToArray());
        Assert.ThrowsAny<Exception>(CreateReader);
        // Neither the closed nor the failed reader may keep the file.
        File.Move(_path, _path + ".moved");
        File.Move(_path + ".moved", _path);
        File.WriteAllBytes(_path, [1]);
    }

    [Fact]
    public async Task NewerRequestStopsTheOlderAndEachGetsOneReply()
    {
        File.WriteAllBytes(_path, [1]);
        using var started = new ManualResetEventSlim();
        var first = new FakeReader((_, token) =>
        {
            started.Set();
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            token.ThrowIfCancellationRequested();
            return Part(1);
        });
        var second = new FakeReader((_, _) => Part(7));
        var scheduler = new AudioWaveformScheduler(Reply, (_, _, name) => name == "first" ? first : second);
        SafeFileHandle firstSource = Open(), secondSource = Open();
        Task firstOpen = scheduler.OpenAsync(new PreviewAudioWaveformOpen("1", "a", 0, 1, "first", 0), firstSource);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        await scheduler.OpenAsync(new PreviewAudioWaveformOpen("2", "b", 0, 1, "second", 0), secondSource);
        await firstOpen;
        Assert.Null(ReplyTo("1"));
        Assert.Equal([7], ReplyTo("2")!.Values);
        Assert.True(firstSource.IsClosed && secondSource.IsClosed);
        Assert.True(first.Disposed && !second.Disposed);
    }

    [Fact]
    public async Task OnlyTheOpenWaveformGoesOnUntilItIsClosedOrEnds()
    {
        File.WriteAllBytes(_path, [1]);
        var readers = new List<FakeReader>();
        byte next = 0;
        var scheduler = new AudioWaveformScheduler(Reply, (_, _, _) =>
        {
            readers.Add(new FakeReader((_, _) => Part(++next, ended: next == 5)));
            return readers[^1];
        });
        await scheduler.OpenAsync(new PreviewAudioWaveformOpen("1", "a", 0, 1, "file", 2_500), Open());
        Assert.Equal(TimeSpan.FromSeconds(2.5), readers[0].Start);
        await scheduler.ContinueAsync(new PreviewAudioWaveformContinue("2", "a"));
        await scheduler.ContinueAsync(new PreviewAudioWaveformContinue("3", "other"));
        await scheduler.CloseAsync("other");
        await scheduler.ContinueAsync(new PreviewAudioWaveformContinue("4", "a"));
        Assert.Equal([2], ReplyTo("2")!.Values);
        Assert.Null(ReplyTo("3"));
        Assert.Equal([3], ReplyTo("4")!.Values);
        Assert.False(readers[0].Disposed);

        await scheduler.CloseAsync("a");
        Assert.True(readers[0].Disposed);
        await scheduler.ContinueAsync(new PreviewAudioWaveformContinue("5", "a"));
        Assert.Null(ReplyTo("5"));

        await scheduler.OpenAsync(new PreviewAudioWaveformOpen("6", "a", 0, 1, "file", 0), Open());
        Assert.False(readers[1].Disposed);
        await scheduler.ContinueAsync(new PreviewAudioWaveformContinue("7", "a"));
        Assert.True(ReplyTo("7")!.Ended && readers[1].Disposed);

        // Another preview takes over.
        await scheduler.OpenAsync(new PreviewAudioWaveformOpen("8", "a", 0, 1, "file", 0), Open());
        await scheduler.CloseAsync(null);
        Assert.True(readers[2].Disposed);
    }

    [Fact]
    public async Task StuckCodecIsAnsweredAtTheDeadlineAndKeepsItsSource()
    {
        File.WriteAllBytes(_path, [1]);
        using var release = new ManualResetEventSlim();
        var reader = new FakeReader((_, _) => { release.Wait(); return Part(1); });
        var scheduler = new AudioWaveformScheduler(Reply, (_, _, _) => reader, TimeSpan.FromMilliseconds(50));
        SafeFileHandle source = Open();
        await scheduler.OpenAsync(new PreviewAudioWaveformOpen("1", "a", 0, 1, "stuck", 0), source);
        Assert.Null(ReplyTo("1"));
        Task close = scheduler.CloseAsync("a");
        Assert.False(source.IsClosed || reader.Disposed || close.IsCompleted);
        release.Set();
        await close.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(SpinWait.SpinUntil(() => source.IsClosed && reader.Disposed, TimeSpan.FromSeconds(10)));
    }

    [MediaFoundationFact]
    public async Task HostMeasuresWithoutAnyPreviewAndReleasesTheFile()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string pipeName = $"quicklook_next_raster_audio_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        WriteWave(50, 44_100, 16, 2);
        using Process host = Process.Start(new ProcessStartInfo(
            Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        bool hostExited = false;
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.True(Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token)).AudioWaveformSupported);

            string waveformId = NewId();
            AssertPart(await OpenOnHostAsync(channel, host, waveformId, 20_000, 0, timeout.Token), 10, 40);
            string requestId = NewId();
            await channel.SendAsync(new PreviewAudioWaveformContinue(requestId, waveformId), timeout.Token);
            var reply = Assert.IsType<PreviewAudioWaveformReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(requestId, reply.RequestId);
            AssertPart(reply.Levels, 40, 50);

            // A wrong length or an impossible start is refused, but still answered.
            Assert.Null(await OpenOnHostAsync(channel, host, waveformId, 0, 1, timeout.Token));
            Assert.Null(await OpenOnHostAsync(channel, host, waveformId, -1, 0, timeout.Token));

            // The file is in use until the App closes it.
            AssertPart(await OpenOnHostAsync(channel, host, waveformId, 0, 0, timeout.Token), 0, 20);
            Assert.ThrowsAny<IOException>(() => File.WriteAllBytes(_path, [1]));
            await channel.SendAsync(new PreviewAudioWaveformClose(waveformId), timeout.Token);
            Assert.True(SpinWait.SpinUntil(TryOverwrite, TimeSpan.FromSeconds(10)));
            Assert.Null(await OpenOnHostAsync(channel, host, waveformId, 0, 0, timeout.Token));
            Assert.False(host.HasExited);
        }
        finally
        {
            hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);

        bool TryOverwrite()
        {
            try
            {
                File.WriteAllBytes(_path, "not a sound"u8.ToArray());
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    private async Task<AudioLevels?> OpenOnHostAsync(
        PipeChannel channel, Process host, string waveformId, long start, long lengthError, CancellationToken token)
    {
        string requestId = NewId();
        var source = WindowsHandleTransfer.OpenReadOnlyFile(_path);
        using (source.Handle)
        {
            await channel.SendAsync(new PreviewAudioWaveformOpen(
                requestId, waveformId, WindowsHandleTransfer.DuplicateFileToProcess(source.Handle, host.SafeHandle),
                source.Length + lengthError, _path, start), token);
        }
        var reply = Assert.IsType<PreviewAudioWaveformReady>(await channel.ReceiveAsync(token));
        Assert.Equal(requestId, reply.RequestId);
        return reply.Levels;
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private AudioWaveformReader CreateReader()
    {
        var source = WindowsHandleTransfer.OpenReadOnlyFile(_path);
        using (source.Handle)
            return new AudioWaveformReader(source.Handle, source.Length, _path);
    }

    private Task Reply(ControlMessage message)
    {
        lock (_replies)
            _replies.Add((PreviewAudioWaveformReady)message);
        return Task.CompletedTask;
    }

    private AudioLevels? ReplyTo(string requestId)
    {
        lock (_replies)
            return Assert.Single(_replies, reply => reply.RequestId == requestId).Levels;
    }

    private static AudioLevels Part(byte level, bool ended = false) => new(0, [level], ended);

    private SafeFileHandle Open() => WindowsHandleTransfer.OpenReadOnlyFile(_path).Handle;

    // The sound of WriteWave changes at every full second.
    private static void AssertPart(AudioLevels? levels, double from, double to)
    {
        Assert.NotNull(levels);
        Assert.True(levels.IsValid());
        Assert.Equal((long)(from * AudioLevels.PerSecond), levels.First);
        Assert.Equal((int)Math.Round((to - from) * AudioLevels.PerSecond), levels.Values.Length);
        for (int i = 0; i < levels.Values.Length; i++)
        {
            long second = (levels.First + i) / AudioLevels.PerSecond;
            Assert.Equal(LoudnessAt(second), AudioLevels.Decode(levels.Values[i]), 0.03);
        }
    }

    private static double LoudnessAt(long second) => second * 7 % 5 * 0.2;

    private sealed class FakeReader(Func<TimeSpan?, CancellationToken, AudioLevels> read) : IAudioLevelReader
    {
        public TimeSpan? Start { get; private set; }
        public bool Disposed { get; private set; }

        public AudioLevels Seek(TimeSpan start, CancellationToken token)
        {
            Start = start;
            return read(start, token);
        }

        public AudioLevels ReadNext(CancellationToken token) => read(null, token);

        public void Dispose() => Disposed = true;
    }

    private void WriteWave(int seconds, int rate, int bits, int channels)
    {
        int frame = bits / 8 * channels, length = seconds * rate * frame;
        byte[] file = new byte[44 + length];
        Span<byte> header = file;
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], 36 + length);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], rate * frame);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], (short)frame);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], (short)bits);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], length);
        for (int i = 0, offset = 44; i < seconds * rate * channels; i++, offset += bits / 8)
        {
            // A square wave has the same loudness in every section.
            double value = (i / channels / 20 % 2 == 0 ? 1 : -1) * LoudnessAt(i / channels / rate);
            if (bits == 8)
                file[offset] = (byte)(128 + value * 127);
            else if (bits == 16)
                BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(offset), (short)(value * 32_767));
            else
                BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(offset + 1), (short)(value * 32_767));
        }
        File.WriteAllBytes(_path, file);
    }
}
