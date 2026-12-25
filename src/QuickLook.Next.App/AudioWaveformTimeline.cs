using System.Runtime.InteropServices;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal enum AudioWaveformLoad { None, Open, Continue }

/// <summary>A bar at a moment of the file, in seconds. The loudness goes from 0 to 1.</summary>
internal readonly record struct AudioWaveformBar(double Time, double Loudness);

/// <summary>
/// The measured part of an audio file around the moment that is playing. Not thread safe.
/// </summary>
internal sealed class AudioWaveformTimeline
{
    /// <summary>What the whole width shows; the playing moment is in the middle.</summary>
    public const double WindowSeconds = 10;

    // Enough for the right half of the window at double speed while the host measures the next part.
    private const double SecondsInReserve = 12;
    private const double NarrowestBarDistance = 4;

    private readonly List<byte> _levels = [];
    private long _first;
    private bool _ended;

    public bool HasLevels => _levels.Count > 0;

    /// <summary>The loudest level of this file so far. Grows only, so that the bars keep their scale.</summary>
    public double Loudest { get; private set; }

    private double Start => (double)_first / AudioLevels.PerSecond;
    private double End => (double)(_first + _levels.Count) / AudioLevels.PerSecond;

    public void Clear()
    {
        _levels.Clear();
        _first = 0;
        _ended = false;
        Loudest = 0;
    }

    /// <summary>Levels that do not follow the last ones replace them.</summary>
    public void Add(AudioLevels levels, bool follows)
    {
        if (!follows || levels.First != _first + _levels.Count)
        {
            _levels.Clear();
            _first = levels.First;
        }
        _levels.AddRange(levels.Values);
        _ended = levels.Ended;
        foreach (byte level in levels.Values)
            Loudest = Math.Max(Loudest, AudioLevels.Decode(level));
    }

    /// <summary>What to ask for next while the file plays at this position.</summary>
    public AudioWaveformLoad NextLoad(double position)
    {
        if (!HasLevels || position < Start)
            return AudioWaveformLoad.Open;
        if (_ended)
            return AudioWaveformLoad.None;
        if (position > End + WindowSeconds / 2)
            return AudioWaveformLoad.Open;
        return position > End - SecondsInReserve ? AudioWaveformLoad.Continue : AudioWaveformLoad.None;
    }

    /// <summary>Seconds between two bars. Always whole levels, so that a bar never changes while it moves.</summary>
    public static double BarSeconds(double pixelsPerSecond)
    {
        double levelWidth = pixelsPerSecond / AudioLevels.PerSecond;
        return levelWidth > 0 ? Math.Ceiling(NarrowestBarDistance / levelWidth) / AudioLevels.PerSecond : 0;
    }

    /// <summary>The bars between two moments as far as they are measured.</summary>
    public List<AudioWaveformBar> CreateBars(double from, double to, double barSeconds)
    {
        var bars = new List<AudioWaveformBar>();
        int length = (int)Math.Round(barSeconds * AudioLevels.PerSecond);
        if (length <= 0 || !HasLevels)
            return bars;
        ReadOnlySpan<byte> levels = CollectionsMarshal.AsSpan(_levels);
        long firstBar = (long)Math.Floor(Math.Max(from, Start) / barSeconds);
        long lastBar = (long)Math.Ceiling(Math.Min(to, End) / barSeconds);
        for (long bar = firstBar; bar < lastBar; bar++)
        {
            int start = (int)Math.Clamp(bar * length - _first, 0, levels.Length);
            int end = (int)Math.Clamp((bar + 1) * length - _first, 0, levels.Length);
            if (start == end)
                continue;
            // The average keeps short pauses visible.
            double sum = 0;
            foreach (byte level in levels[start..end])
                sum += AudioLevels.Decode(level);
            bars.Add(new AudioWaveformBar((bar + 0.5) * barSeconds, sum / (end - start)));
        }
        return bars;
    }
}
