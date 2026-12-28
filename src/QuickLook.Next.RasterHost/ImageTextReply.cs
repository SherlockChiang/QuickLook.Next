using System.Buffers;
using System.Text.Json;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

/// <summary>Fit a validated result into one control message without building an oversized JSON string.</summary>
internal static class ImageTextReply
{
    public static PreviewImageTextReady Fit(PreviewImageTextReady reply, CancellationToken token)
    {
        if (reply.Text is not { Lines.Count: > 0 } text)
            return reply;

        // Include both request IDs and the protocol discriminator. Empty arrays already pay for
        // their brackets. UTF-8 byte counts bound the pipe's UTF-16 character counts, including
        // escaped text. The JSON literal false is one character longer than true.
        var empty = reply with { Text = text with { Lines = [], Truncated = false } };
        long remaining = PipeChannel.MaxControlLineChars - ProtocolJson.Serialize(empty).Length;
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        for (int i = 0; i < text.Lines.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            ImageTextLine line = text.Lines[i];
            remaining -= Size(line with { Words = [] }) + (i == 0 ? 0 : 1);
            for (int j = 0; j < line.Words.Count; j++)
            {
                remaining -= Size(line.Words[j]) + (j == 0 ? 0 : 1);
                if (remaining >= 0)
                    continue;

                var prefix = text.Lines.Take(i).ToList();
                if (j > 0)
                    prefix.Add(line with { Words = line.Words.Take(j).ToArray() });
                return reply with { Text = text with { Lines = prefix, Truncated = true } };
            }
        }
        return reply;

        long Size<T>(T value)
        {
            buffer.Clear();
            writer.Reset(buffer);
            JsonSerializer.Serialize(writer, value, ProtocolJson.Options);
            return writer.BytesCommitted + writer.BytesPending;
        }
    }
}
