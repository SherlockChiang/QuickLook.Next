using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>What the player found out about a file when it opened it.</summary>
internal sealed record MediaFacts
{
    public uint Width { get; init; }
    public uint Height { get; init; }
    public double DurationSeconds { get; init; }
    public double FrameRate { get; init; }
    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    /// <summary>The file has a picture, but Windows cannot decode it and would play the sound alone.</summary>
    public bool LacksVideoDecoder { get; init; }
    /// <summary>The file has sound, but Windows cannot decode it and would play the picture alone.</summary>
    public bool LacksAudioDecoder { get; init; }

    /// <summary>Whether a file that could be a video turned out to be a sound recording.</summary>
    public bool IsSoundOnly => Width == 0 && !LacksVideoDecoder && AudioCodec is not null;

    /// <summary>Completes what the file's own index said about it.</summary>
    /// <param name="silentFormat">Names the codec of a sound that cannot be played.</param>
    public PreviewReady ApplyTo(PreviewReady ready, string silentFormat)
    {
        string? audio = LacksAudioDecoder ? string.Format(silentFormat, AudioCodec ?? "?") : AudioCodec;
        string codecs = string.Join(" · ", new[] { VideoCodec, audio }.Where(name => !string.IsNullOrEmpty(name)));
        // Windows reports half the real rate for Matroska files.
        bool halved = PreviewMetadata.ExtractContainer(ready.TextContent).StartsWith("Matroska", StringComparison.Ordinal);
        bool resized = MediaPlaybackPolicy.CorrectsSize(ready.SourceWidth, ready.SourceHeight, Width, Height);
        return ready with
        {
            SourceWidth = resized ? (int)Width : ready.SourceWidth,
            SourceHeight = resized ? (int)Height : ready.SourceHeight,
            DurationSeconds = double.IsFinite(DurationSeconds) ? Math.Max(0, DurationSeconds) : 0,
            FrameRate = ready.FrameRate > 0 || halved || !double.IsFinite(FrameRate) ? ready.FrameRate : FrameRate,
            CodecText = codecs.Length > 0 ? codecs : null,
        };
    }

    /// <summary>The usual name of a Media Foundation subtype, or null for one that says nothing to a reader.</summary>
    public static string? CodecName(string? subtype)
    {
        string code = (subtype ?? "").Trim().ToUpperInvariant();
        if (Guid.TryParse(code, out Guid id))
            code = ReadFourCharacters(id);
        return code switch
        {
            "H264" or "H264ES" or "AVC1" or "X264" => "H.264",
            "HEVC" or "HEVCES" or "HVC1" or "HEV1" or "H265" => "HEVC",
            "AV1" or "AV01" => "AV1",
            "VP9" or "VP90" => "VP9",
            "VP8" or "VP80" => "VP8",
            "MPEG1" or "MPG1" => "MPEG-1",
            "MPEG2" or "MPG2" => "MPEG-2",
            "MP4V" or "MP4S" or "M4S2" or "XVID" or "DIVX" or "DX50" or "MP43" => "MPEG-4",
            "H263" => "H.263",
            "MJPG" => "Motion JPEG",
            "WMV1" or "WMV2" or "WMV3" => "WMV",
            "WVC1" => "VC-1",
            "APCH" or "APCN" or "APCS" or "APCO" or "AP4H" or "AP4X" => "ProRes",
            "DVHD" or "DVH5" or "DVSD" or "DVC" or "DV25" or "DV50" => "DV",
            "AAC" => "AAC",
            "AC3" => "AC-3",
            "EAC3" => "E-AC-3",
            "DTS" => "DTS",
            "TRUEHD" => "Dolby TrueHD",
            "MP3" => "MP3",
            "MPEG" => "MPEG Audio",
            "FLAC" => "FLAC",
            "ALAC" => "ALAC",
            "OPUS" => "Opus",
            "VORBIS" => "Vorbis",
            "PCM" or "FLOAT" => "PCM",
            "WMA8" or "WMA9" => "WMA",
            "AMRNB" or "AMRWB" => "AMR",
            _ => null,
        };
    }

    private static string ReadFourCharacters(Guid id)
    {
        string text = id.ToString("D").ToUpperInvariant();
        switch (text)
        {
            case "A2E58EB7-0FA9-48BB-A40C-FA0E156D0645" or "00002001-0000-0010-8000-00AA00389B71":
                return "DTS";
            case "EB27CEC4-163E-4CA3-8B74-8E25F91B517E":
                return "TRUEHD";
        }

        // Windows keeps the four characters of a codec in the first field, those from QuickTime reversed.
        bool reversed = text.EndsWith("-767A-494D-B478-F29D25DC9037", StringComparison.Ordinal);
        if (!reversed && !text.EndsWith("-0000-0010-8000-00AA00389B71", StringComparison.Ordinal))
            return "";
        Span<byte> characters = stackalloc byte[16];
        id.TryWriteBytes(characters);
        characters = characters[..4];
        if (reversed)
            characters.Reverse();
        return System.Text.Encoding.ASCII.GetString(characters).ToUpperInvariant();
    }
}
