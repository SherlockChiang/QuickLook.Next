namespace QuickLook.Next.RasterHost;

// The identity comes from the adopted HANDLE. The logical name selects a codec; it never finds a
// file, so a replaced or edited file cannot match pixels decoded from its predecessor.
internal sealed record DecodedImageKey(
    string Identity, string LogicalName, uint TargetWidth, uint TargetHeight, bool Hdr);

/// <summary>
/// The last few window-sized decodes, so moving between neighboring images skips the decoder.
/// Four entries keep the current image, both neighbors, and the one being decoded next.
/// </summary>
internal sealed class DecodedImageCache(int maxEntries = 4, long maxBytes = 96L * 1024 * 1024)
{
    private readonly object _sync = new();
    private readonly List<(DecodedImageKey Key, NativeDecodedImage Image)> _entries = []; // Oldest use first.

    public NativeDecodedImage? Find(DecodedImageKey key)
    {
        lock (_sync)
        {
            int index = _entries.FindIndex(entry => entry.Key == key);
            if (index < 0)
                return null;
            var entry = _entries[index];
            _entries.RemoveAt(index);
            _entries.Add(entry);
            return entry.Image;
        }
    }

    public void Store(DecodedImageKey key, NativeDecodedImage image)
    {
        if (Size(image) > maxBytes)
            return;
        lock (_sync)
        {
            _entries.RemoveAll(entry => entry.Key == key);
            _entries.Add((key, image));
            while (_entries.Count > maxEntries || _entries.Sum(entry => Size(entry.Image)) > maxBytes)
                _entries.RemoveAt(0);
        }
    }

    public void Clear()
    {
        lock (_sync)
            _entries.Clear();
    }

    private static long Size(NativeDecodedImage image)
        => image.Bgra.LongLength + (image.Rgba16Float?.LongLength ?? 0);
}
