using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class RasterHostImageBackdropTests
{
    [Fact]
    public async Task The_backdrop_is_shared_without_a_preview_and_a_refusal_keeps_the_host_alive()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string pipeName = $"quicklook_next_raster_backdrop_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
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
            Assert.True(Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token)).ImageBackdropSupported);

            var shared = new List<PreviewImageBackdropReady>();
            async Task<ControlMessage?> OpenAsync()
            {
                string id = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                await channel.SendAsync(new PreviewImageBackdropOpen(id, (ImageBackdropKind)(shared.Count % 3)), timeout.Token);
                ControlMessage? reply = await channel.ReceiveAsync(timeout.Token);
                Assert.Equal(id, reply is PreviewError error ? error.RequestId : (reply as PreviewImageBackdropReady)?.RequestId);
                return reply;
            }

            // Every transfer that is not confirmed keeps its handle, so the host has to refuse at some point.
            while (await OpenAsync() is PreviewImageBackdropReady ready)
            {
                using var local = new SafeFileHandle(
                    WindowsHandleTransfer.DuplicateHandleFromProcess(host.SafeHandle, ready.SharedHandle), ownsHandle: true);
                Assert.False(local.IsInvalid);
                shared.Add(ready);
                Assert.True(shared.Count < 1000);
            }
            Assert.NotEmpty(shared);

            foreach (PreviewImageBackdropReady ready in shared)
                await channel.SendAsync(new PreviewSurfaceRelease(ready.TransferId), timeout.Token);
            Assert.IsType<PreviewImageBackdropReady>(await OpenAsync());

            // Like every invalid message, an unknown kind ends the host.
            await channel.SendAsync(
                new PreviewImageBackdropOpen(new string('a', 32), (ImageBackdropKind)3), timeout.Token);
            Assert.Null(await channel.ReceiveAsync(timeout.Token));
        }
        finally
        {
            hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }
}
