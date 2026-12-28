using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class RasterHostSvgTests
{
    [Theory]
    [InlineData(400, false)]
    [InlineData(300, true)]
    public async Task Svg_is_rendered_to_a_bounded_shared_surface(int filledWidth, bool transparent)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string pipeName = $"quicklook_next_raster_svg_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.svg");
        bool hostExited = false;

        try
        {
            await File.WriteAllTextAsync(physicalPath,
                $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"400\" height=\"200\"><rect width=\"{filledWidth}\" height=\"200\" fill=\"#2463eb\"/></svg>",
                timeout.Token);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            var probe = new FileProbe(logicalPath, ".svg", "<svg"u8.ToArray())
            {
                Kind = "image",
                Size = new FileInfo(physicalPath).Length,
            };
            var pinnedInput = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinnedInput.Handle, host.SafeHandle);
            pinnedInput.Handle.Dispose();
            await channel.SendAsync(new PreviewOpenHandle(requestId, hostHandle, pinnedInput.Length, logicalPath, probe)
            {
                TargetWidth = 100,
                TargetHeight = 100,
            }, timeout.Token);

            PreviewSurface? surface = null;
            PreviewReady? ready = null;
            PreviewImageWaveform? waveform = null;
            while (surface is null || ready is null || waveform is null)
            {
                ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                    ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed before completing the SVG preview");
                if (message is PreviewError error)
                    throw new Xunit.Sdk.XunitException(error.Message);
                if (message is PreviewSurface receivedSurface)
                {
                    surface = receivedSurface;
                    using var localSurfaceHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle(
                        WindowsHandleTransfer.DuplicateHandleFromProcess(host.SafeHandle, surface.SharedHandle),
                        ownsHandle: true);
                    Assert.False(localSurfaceHandle.IsInvalid);
                    await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                }
                ready = message as PreviewReady ?? ready;
                waveform = message as PreviewImageWaveform ?? waveform;
            }

            string inputDirectory = Path.Combine(
                Path.GetTempPath(), "QuickLookNext", "raster-inputs", host.Id.ToString(), "input-" + requestId);
            Assert.False(Directory.Exists(inputDirectory));
            Assert.False(TryOverwriteFile(physicalPath));
            Assert.Equal((100u, 50u), (surface.Width, surface.Height));
            Assert.Equal(transparent, surface.HasTransparency);
            Assert.Equal(requestId, waveform.RequestId);
            Assert.Equal((192, 96), (waveform.Waveform.Width, waveform.Waveform.Height));
            Assert.Equal(192 * 96 * 3, waveform.Waveform.RgbDensity.Length);
            Assert.Contains(waveform.Waveform.RgbDensity, value => value > 0);
            Assert.Equal("image", ready.Kind);
            Assert.Equal((100d, 50d), (ready.PreferredWidth, ready.PreferredHeight));
            await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    private static bool TryOverwriteFile(string path)
    {
        try
        {
            File.WriteAllText(path, "released");
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
            await Task.Delay(20, cancellationToken);
    }
}
