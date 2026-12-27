using System.Globalization;

namespace QuickLook.Next.App;

internal enum MediaKeyCommand
{
    None,
    Seek,
    StepFrame,
    ChangeRate,
    ToggleMute,
    TogglePlayback,
    CopyFrame,
    ClosePreview,
}

/// <summary>Keys and limits for the media preview, independent of the player.</summary>
internal static class MediaPlaybackPolicy
{
    public static readonly IReadOnlyList<double> Rates = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0];
    private static readonly TimeSpan FirstPictureDelay = TimeSpan.FromMilliseconds(30);
    // The timeline and its buttons need about this much room.
    private const double MinVideoWidth = 480;
    private const double MinVideoHeight = 270;
    private const double AspectTolerance = 0.02;
    // It is read from the file, and a menu is as wide as its longest line.
    private const int MaxTrackNameLength = 60;
    private const int Space = 0x20;
    private const int Left = 0x25;
    private const int Right = 0x27;
    private const int Comma = 0xBC;
    private const int Period = 0xBE;
    private const int OpenBracket = 0xDB;
    private const int CloseBracket = 0xDD;

    /// <summary>
    /// Space closes a passive preview. After a deliberate player action it controls playback.
    /// Left and Right seek, leaving Up and Down for moving between files.
    /// The amount is in seconds for seeking and in steps for frames and for the speed.
    /// </summary>
    public static (MediaKeyCommand Command, int Amount) Resolve(int virtualKey, bool controlDown, bool shiftDown, bool engaged)
        => (virtualKey, controlDown, shiftDown) switch
        {
            (Left, false, _) => (MediaKeyCommand.Seek, shiftDown ? -30 : -5),
            (Right, false, _) => (MediaKeyCommand.Seek, shiftDown ? 30 : 5),
            (Comma, false, false) => (MediaKeyCommand.StepFrame, -1),
            (Period, false, false) => (MediaKeyCommand.StepFrame, 1),
            (OpenBracket, false, false) => (MediaKeyCommand.ChangeRate, -1),
            (CloseBracket, false, false) => (MediaKeyCommand.ChangeRate, 1),
            ('M', false, false) => (MediaKeyCommand.ToggleMute, 0),
            ('C', true, false) => (MediaKeyCommand.CopyFrame, 0),
            (Space, false, false) when !engaged => (MediaKeyCommand.ClosePreview, 0),
            (Space or 'P', false, false) => (MediaKeyCommand.TogglePlayback, 0),
            _ => (MediaKeyCommand.None, 0),
        };

    /// <summary>Holding a key keeps seeking, but must not flip a switch back and forth.</summary>
    public static bool ActsWhileHeld(MediaKeyCommand command)
        => command is MediaKeyCommand.Seek or MediaKeyCommand.StepFrame or MediaKeyCommand.ChangeRate;

    public static TimeSpan SeekTarget(TimeSpan from, TimeSpan duration, int seconds)
    {
        TimeSpan target = from + TimeSpan.FromSeconds(seconds);
        return target < TimeSpan.Zero ? TimeSpan.Zero : target > duration ? duration : target;
    }

    /// <summary>
    /// Whether the timeline and the buttons stay during playback although nothing happens. They cover
    /// nothing in a sound file. A pointer that rests on them is no reason, because it stays where it
    /// clicked last.
    /// </summary>
    public static bool KeepsControls(bool showsPicture, bool pointerDown, bool keyboardInControls, bool menuOpen)
        => !showsPicture || pointerDown || keyboardInControls || menuOpen;

    /// <summary>
    /// Whether the first picture is there. The position starts to move a little earlier, and a clip of a
    /// single frame is over before it gets that far.
    /// </summary>
    public static bool HasFirstPicture(TimeSpan position, TimeSpan duration, bool isPlaying)
        => position >= FirstPictureDelay || (position > TimeSpan.Zero && (!isPlaying || position >= duration));

    /// <summary>
    /// The middle of the frame before the one at this position, since the edge between two frames is
    /// rounded to either of them.
    /// </summary>
    public static TimeSpan PreviousFrame(TimeSpan position, double frameRate)
        => TimeSpan.FromSeconds(Math.Max(0, FrameAt(position, frameRate) - 0.5) / frameRate);

    /// <summary>The middle of the frame after the one at this position, or the position in the last one.</summary>
    public static TimeSpan NextFrame(TimeSpan position, TimeSpan duration, double frameRate)
    {
        TimeSpan next = TimeSpan.FromSeconds((FrameAt(position, frameRate) + 1.5) / frameRate);
        return next < duration ? next : position;
    }

    // A little tolerance, because the start of a frame reads back slightly early.
    private static double FrameAt(TimeSpan position, double frameRate)
        => Math.Floor(position.TotalSeconds * frameRate + 0.05);

    /// <summary>The next listed speed, also from one between them.</summary>
    public static double NextRate(double current, int steps)
        => steps < 0
            ? Rates.LastOrDefault(rate => rate < current - 0.01, Math.Min(current, Rates[0]))
            : Rates.FirstOrDefault(rate => rate > current + 0.01, Math.Max(current, Rates[^1]));

    /// <summary>
    /// Windows plays Ogg files and MIDI scores, but gives their sound to no one except its own player.
    /// </summary>
    public static bool HasWaveform(string extension)
        => extension.ToLowerInvariant() is not (".ogg" or ".oga" or ".opus" or ".mid" or ".midi");

    /// <summary>Content size for a video, never enlarged; the preferred size stands in for an unknown one.</summary>
    public static (double Width, double Height) FitContent(
        int videoWidth, int videoHeight, double preferredWidth, double preferredHeight, (double Width, double Height) max)
    {
        bool known = videoWidth > 0 && videoHeight > 0;
        double width = known ? videoWidth : preferredWidth;
        double height = known ? videoHeight : preferredHeight;
        double scale = Math.Min(1.0, Math.Min(max.Width / width, max.Height / height));
        return known
            ? (Math.Max(width * scale, Math.Min(MinVideoWidth, max.Width)),
               Math.Max(height * scale, Math.Min(MinVideoHeight, max.Height)))
            : (width * scale, height * scale);
    }

    /// <summary>Whether the player's size corrects the one read from the file, which may be missing.</summary>
    public static bool CorrectsSize(int knownWidth, int knownHeight, uint naturalWidth, uint naturalHeight)
        => naturalWidth is > 0 and <= 65_535
            && naturalHeight is > 0 and <= 65_535
            && (knownWidth <= 0 || knownHeight <= 0
                || Math.Abs((double)naturalWidth / naturalHeight * knownHeight / knownWidth - 1) > AspectTolerance);

    /// <summary>A moment, with hours once the file is that long.</summary>
    public static string FormatTime(TimeSpan time, TimeSpan duration)
    {
        if (time < TimeSpan.Zero)
            time = TimeSpan.Zero;
        return time.TotalHours >= 1 || duration.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time:mm\\:ss}"
            : time.ToString("m\\:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>A loudspeaker with as many waves as the sound is loud.</summary>
    public static string VolumeGlyph(double volume, bool isMuted)
        => isMuted ? "\uE74F" : volume switch
        {
            <= 0 => "\uE992",
            < 0.34 => "\uE993",
            < 0.67 => "\uE994",
            _ => "\uE995",
        };

    /// <summary>What a sound or subtitle track is called: its own name, its language or its number.</summary>
    public static string TrackName(string? label, string? language, int index, string numberFormat)
    {
        string spoken = "";
        if (!string.IsNullOrWhiteSpace(language) && !language.Equals("und", StringComparison.OrdinalIgnoreCase))
        {
            try { spoken = CultureInfo.GetCultureInfo(language, predefinedOnly: true).DisplayName; }
            catch (CultureNotFoundException) { spoken = language; }
        }
        string own = string.Join(' ', (label ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (own.Length == 0)
            own = spoken.Length > 0 ? spoken : string.Format(CultureInfo.CurrentCulture, numberFormat, index + 1);
        else if (spoken.Length > 0 && !own.Contains(spoken, StringComparison.CurrentCultureIgnoreCase))
            own = $"{own} ({spoken})";
        return own.Length <= MaxTrackNameLength ? own : own[..MaxTrackNameLength] + "…";
    }

    public static double NormalizeVolume(double volume)
        => double.IsFinite(volume) ? Math.Clamp(volume, 0, 1) : 1;
}
