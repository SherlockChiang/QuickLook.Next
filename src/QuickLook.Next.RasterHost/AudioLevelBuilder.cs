using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

/// <summary>Turns decoded samples into loudness levels that are bound to the clock of the file.</summary>
internal sealed class AudioLevelBuilder(long first)
{
    private readonly List<(double Energy, long Samples)> _levels = [];
    private long _first = first;
    private byte _last;

    /// <summary>Samples before the first level or far behind it are left out.</summary>
    public void Add(TimeSpan time, ReadOnlySpan<short> samples, int channels, int rate)
    {
        long start = (long)Math.Round(time.TotalSeconds * rate);
        long frames = samples.Length / channels;
        long done = Math.Max(0, -start);
        while (done < frames)
        {
            long level = (start + done) * AudioLevels.PerSecond / rate;
            long nextLevel = ((level + 1) * rate + AudioLevels.PerSecond - 1) / AudioLevels.PerSecond - start;
            long end = Math.Min(nextLevel, frames);
            if (level >= _first + AudioLevels.MaxCount)
                return;
            if (level >= _first)
                AddToLevel((int)(level - _first), samples[(int)(done * channels)..(int)(end * channels)]);
            done = end;
        }
    }

    /// <summary>Everything measured so far.</summary>
    public byte[] TakeAll() => Take(_levels.Count);

    /// <summary>
    /// Removes the next levels. A decoder may leave out a moment after a seek; such a level repeats the
    /// one before it, because a gap would look like silence.
    /// </summary>
    public byte[] Take(int count)
    {
        var values = new byte[count];
        for (int i = 0; i < count; i++)
        {
            if (i < _levels.Count && _levels[i] is { Samples: > 0 } level)
                _last = AudioLevels.Encode(Math.Sqrt(level.Energy / level.Samples) / -(double)short.MinValue);
            values[i] = _last;
        }
        _levels.RemoveRange(0, Math.Min(count, _levels.Count));
        _first += count;
        return values;
    }

    /// <summary>Forgets what follows the levels taken so far, because the decoder starts again there.</summary>
    public void Restart() => _levels.Clear();

    private void AddToLevel(int index, ReadOnlySpan<short> samples)
    {
        while (_levels.Count <= index)
            _levels.Add(default);
        long sum = 0;
        foreach (short sample in samples)
            sum += sample * sample;
        (double energy, long count) = _levels[index];
        _levels[index] = (energy + sum, count + samples.Length);
    }
}
