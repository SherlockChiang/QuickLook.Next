using System.Globalization;
using QuickLook.Next.Contracts;

namespace QuickLook.Next.App;

internal static class ImageMetadataRows
{
    private static readonly IReadOnlyDictionary<int, string> ExposureProgramResourceKeys = new Dictionary<int, string>
    {
        [0] = "ImageMetadataValueNotDefined",
        [1] = "ImageMetadataValueManual",
        [2] = "ImageMetadataValueNormalProgram",
        [3] = "ImageMetadataValueAperturePriority",
        [4] = "ImageMetadataValueShutterPriority",
        [5] = "ImageMetadataValueCreativeProgram",
        [6] = "ImageMetadataValueActionProgram",
        [7] = "ImageMetadataValuePortraitMode",
        [8] = "ImageMetadataValueLandscapeMode",
    };
    private static readonly IReadOnlyDictionary<int, string> ExposureModeResourceKeys = new Dictionary<int, string>
    {
        [0] = "ImageMetadataValueAutoExposure",
        [1] = "ImageMetadataValueManualExposure",
        [2] = "ImageMetadataValueAutoBracket",
    };
    private static readonly IReadOnlyDictionary<int, string> MeteringModeResourceKeys = new Dictionary<int, string>
    {
        [0] = "ImageMetadataValueUnknown",
        [1] = "ImageMetadataValueAverage",
        [2] = "ImageMetadataValueCenterWeightedAverage",
        [3] = "ImageMetadataValueSpot",
        [4] = "ImageMetadataValueMultiSpot",
        [5] = "ImageMetadataValuePattern",
        [6] = "ImageMetadataValuePartial",
        [255] = "ImageMetadataValueOther",
    };
    private static readonly IReadOnlyDictionary<int, string> WhiteBalanceResourceKeys = new Dictionary<int, string>
    {
        [0] = "ImageMetadataValueAuto",
        [1] = "ImageMetadataValueManual",
    };
    private static readonly IReadOnlyDictionary<int, string> LightSourceResourceKeys = new Dictionary<int, string>
    {
        [0] = "ImageMetadataValueUnknown",
        [1] = "ImageMetadataValueDaylight",
        [2] = "ImageMetadataValueFluorescent",
        [3] = "ImageMetadataValueTungsten",
        [4] = "ImageMetadataValueFlash",
        [9] = "ImageMetadataValueFineWeather",
        [10] = "ImageMetadataValueCloudy",
        [11] = "ImageMetadataValueShade",
        [12] = "ImageMetadataValueDaylightFluorescent",
        [13] = "ImageMetadataValueDayWhiteFluorescent",
        [14] = "ImageMetadataValueCoolWhiteFluorescent",
        [15] = "ImageMetadataValueWhiteFluorescent",
        [17] = "ImageMetadataValueStandardLightA",
        [18] = "ImageMetadataValueStandardLightB",
        [19] = "ImageMetadataValueStandardLightC",
        [20] = "D55",
        [21] = "D65",
        [22] = "D75",
        [23] = "D50",
        [24] = "ImageMetadataValueIsoStudioTungsten",
        [255] = "ImageMetadataValueOther",
    };
    private static readonly IReadOnlyDictionary<int, string> ColorSpaceResourceKeys = new Dictionary<int, string>
    {
        [1] = "sRGB",
        [65535] = "ImageMetadataValueUncalibrated",
    };
    private static readonly IReadOnlyDictionary<int, string> NormalHardSoftResourceKeys = new Dictionary<int, string>
    {
        [0] = "ImageMetadataValueNormal",
        [1] = "ImageMetadataValueSoft",
        [2] = "ImageMetadataValueHard",
    };
    private static readonly IReadOnlyDictionary<int, string> GainControlResourceKeys = new Dictionary<int, string>
    {
        [0] = "ImageMetadataValueNone",
        [1] = "ImageMetadataValueLowGainUp",
        [2] = "ImageMetadataValueHighGainUp",
        [3] = "ImageMetadataValueLowGainDown",
        [4] = "ImageMetadataValueHighGainDown",
    };
    private static readonly IReadOnlyDictionary<string, string> ImageMetadataValueResourceKeys =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["uncompressed"] = "ImageMetadataValueUncompressed",
            ["CCITT Group 3 1-D"] = "ImageMetadataValueCcittGroup3OneDimensional",
            ["Group 3 fax"] = "ImageMetadataValueGroup3Fax",
            ["Group 4 fax"] = "ImageMetadataValueGroup4Fax",
            ["LZW"] = "ImageMetadataValueLzw",
            ["JPEG"] = "ImageMetadataValueJpeg",
            ["Deflate"] = "ImageMetadataValueDeflate",
            ["PackBits"] = "ImageMetadataValuePackBits",
            ["grayscale"] = "ImageMetadataValueGrayscale",
            ["truecolor"] = "ImageMetadataValueTruecolor",
            ["indexed color"] = "ImageMetadataValueIndexedColor",
            ["grayscale with alpha"] = "ImageMetadataValueGrayscaleWithAlpha",
            ["truecolor with alpha"] = "ImageMetadataValueTruecolorWithAlpha",
            ["unknown"] = "ImageMetadataValueUnknown",
            ["none"] = "ImageMetadataValueNone",
            ["old JPEG"] = "ImageMetadataValueOldJpeg",
            ["white is zero"] = "ImageMetadataValueWhiteIsZero",
            ["black is zero"] = "ImageMetadataValueBlackIsZero",
            ["palette color"] = "ImageMetadataValuePaletteColor",
            ["transparency mask"] = "ImageMetadataValueTransparencyMask",
            ["separated"] = "ImageMetadataValueSeparated",
            ["sRGB"] = "ImageMetadataValueSrgb",
        };

    public static IReadOnlyList<(string Label, string Value)> Build(ImageMetadata metadata)
    {
        var rows = new List<(string Label, string Value)>();
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelFormat"), metadata.Format);
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelTitle"), metadata.Title);
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelComment"), metadata.Comment);
        AddIfValue(
            rows,
            UiStrings.Get("ImageMetadataLabelDimensions"),
            metadata.Width is > 0 && metadata.Height is > 0
                ? UiStrings.Format(
                    UiStrings.Get("ImageMetadataDimensionsFormat"),
                    metadata.Width.Value,
                    metadata.Height.Value)
                : null);
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelResolution"), FormatResolution(
            metadata.HorizontalResolution,
            metadata.VerticalResolution));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelBitDepth"), metadata.BitDepth?.ToString(CultureInfo.InvariantCulture));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelColorType"), LocalizeImageMetadataValue(metadata.ColorType));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelCompression"), LocalizeImageMetadataValue(metadata.Compression));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelAlpha"), FormatBoolean(metadata.HasAlpha));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelInterlace"), LocalizeImageMetadataValue(metadata.Interlace));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelAnimated"), FormatBoolean(metadata.Animated));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelFrames"), metadata.FrameCount?.ToString(CultureInfo.CurrentCulture));
        AddIfValue(
            rows,
            UiStrings.Get("ImageMetadataLabelAnimationDuration"),
            metadata.DurationMs is > 0
                ? UiStrings.Format(
                    UiStrings.Get("ImageMetadataDurationSecondsFormat"),
                    metadata.DurationMs.Value / 1000.0)
                : null);
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelDateTaken"), FormatExifDateTime(metadata.DateTime));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelCamera"), JoinNonEmpty(metadata.Make, metadata.Model));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelLens"), JoinNonEmpty(metadata.LensMake, metadata.LensModel));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelFocalLength"), FormatDoubleWithUnit(metadata.FocalLength, "ImageMetadataMillimetersFormat"));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelEquivalent35mm"), FormatDoubleWithUnit(metadata.FocalLengthIn35mmFilm, "ImageMetadataMillimetersFormat"));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelAperture"), FormatAperture(metadata.FNumber));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelMaxAperture"), FormatAperture(metadata.MaxAperture));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelShutterSpeed"), FormatExposureSeconds(metadata.ExposureTime));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelIso"), metadata.Iso?.ToString(CultureInfo.CurrentCulture));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelExposureBias"), FormatDoubleWithUnit(metadata.ExposureBias, "ImageMetadataExposureValueFormat"));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelExposureProgram"), FormatExifEnum(metadata.ExposureProgram, ExposureProgramResourceKeys));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelExposureMode"), FormatExifEnum(metadata.ExposureMode, ExposureModeResourceKeys));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelMetering"), FormatExifEnum(metadata.MeteringMode, MeteringModeResourceKeys));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelWhiteBalance"), FormatExifEnum(metadata.WhiteBalance, WhiteBalanceResourceKeys));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelLightSource"), FormatExifEnum(metadata.LightSource, LightSourceResourceKeys));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelFlash"), FormatFlash(metadata.Flash));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelDigitalZoom"), FormatDoubleWithUnit(metadata.DigitalZoomRatio, "ImageMetadataZoomRatioFormat"));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelSubjectDistance"), FormatDoubleWithUnit(metadata.SubjectDistance, "ImageMetadataMetersFormat"));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelOrientation"), metadata.Orientation?.ToString(CultureInfo.CurrentCulture));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelPhotometric"), LocalizeImageMetadataValue(metadata.PhotometricInterpretation));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelContrast"), FormatExifEnum(metadata.Contrast, NormalHardSoftResourceKeys));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelSaturation"), FormatExifEnum(metadata.Saturation, NormalHardSoftResourceKeys));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelSharpness"), FormatExifEnum(metadata.Sharpness, NormalHardSoftResourceKeys));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelGainControl"), FormatExifEnum(metadata.GainControl, GainControlResourceKeys));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelColorSpace"), FormatExifEnum(metadata.ColorSpace, ColorSpaceResourceKeys));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelLocation"), FormatLocation(metadata.Latitude, metadata.Longitude));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelAltitude"), FormatDoubleWithUnit(metadata.Altitude, "ImageMetadataMetersFormat"));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelDirection"), FormatDoubleWithUnit(metadata.Direction, "ImageMetadataDegreesFormat"));
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelSoftware"), metadata.Software);
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelCameraSerial"), metadata.CameraSerial);
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelLensSerial"), metadata.LensSerial);
        AddIfValue(rows, UiStrings.Get("ImageMetadataLabelExifVersion"), metadata.ExifVersion);

        return rows;
    }

    private static string? FormatExifDateTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        string trimmed = value.Trim();
        return trimmed.Length >= 10 && trimmed[4] == ':' && trimmed[7] == ':'
            ? trimmed[..4] + "-" + trimmed[5..7] + "-" + trimmed[8..]
            : trimmed;
    }

    private static string? FormatDoubleWithUnit(double? value, string formatResourceKey)
        => value.HasValue
            ? UiStrings.Format(UiStrings.Get(formatResourceKey), value.Value)
            : null;

    private static string? FormatBoolean(bool? value)
        => value.HasValue
            ? UiStrings.Get(value.Value ? "ImageMetadataValueYes" : "ImageMetadataValueNo")
            : null;

    private static string? FormatAperture(double? value)
        => value is { } aperture && double.IsFinite(aperture) && aperture > 0
            ? UiStrings.Format(UiStrings.Get("ImageMetadataApertureFormat"), aperture)
            : null;

    private static string? FormatExposureSeconds(double? value)
    {
        if (!value.HasValue || value.Value <= 0)
            return null;
        return value.Value < 1.0
            ? UiStrings.Format(UiStrings.Get("ImageMetadataExposureFractionFormat"), Math.Round(1.0 / value.Value))
            : UiStrings.Format(UiStrings.Get("ImageMetadataExposureSecondsFormat"), value.Value);
    }

    private static string? FormatExifEnum(ushort? value, IReadOnlyDictionary<int, string> names)
        => value.HasValue ? FormatExifEnum(value.Value.ToString(CultureInfo.InvariantCulture), names) : null;

    private static string? FormatFlash(ushort? value)
        => value.HasValue ? FormatFlash(value.Value.ToString(CultureInfo.InvariantCulture)) : null;

    private static void AddIfValue(List<(string Label, string Value)> rows, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && value != "Unspecified")
            rows.Add((label, value));
    }

    private static string? JoinNonEmpty(params string?[] values)
    {
        string[] parts = values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim())
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        return parts.Length == 0 ? null : string.Join(" ", parts);
    }

    private static string? FormatResolution(double? horizontal, double? vertical)
    {
        if (!horizontal.HasValue && !vertical.HasValue)
            return null;
        if (horizontal.HasValue && vertical.HasValue
            && Math.Abs(horizontal.Value - vertical.Value) < 0.001)
            return UiStrings.Format(UiStrings.Get("ImageMetadataResolutionDpiFormat"), horizontal.Value);
        if (horizontal.HasValue && vertical.HasValue)
        {
            return UiStrings.Format(
                UiStrings.Get("ImageMetadataResolutionPairDpiFormat"),
                horizontal.Value,
                vertical.Value);
        }
        return UiStrings.Format(
            UiStrings.Get("ImageMetadataResolutionDpiFormat"),
            horizontal ?? vertical!.Value);
    }

    private static string? LocalizeImageMetadataValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        string trimmed = value.Trim();
        return ImageMetadataValueResourceKeys.TryGetValue(trimmed, out string? resourceKey)
            ? UiStrings.Get(resourceKey)
            : trimmed;
    }

    private static string? FormatExifEnum(string? raw, IReadOnlyDictionary<int, string> names)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string trimmed = raw.Trim();
        if (!int.TryParse(trimmed, out int value))
            return trimmed;
        return names.TryGetValue(value, out string? resourceKey)
            ? UiStrings.Get(resourceKey)
            : trimmed;
    }

    private static string? FormatFlash(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!int.TryParse(raw, out int flags))
            return raw;

        var parts = new List<string>();
        parts.Add(UiStrings.Get((flags & 0x1) != 0
            ? "ImageMetadataFlashFired"
            : "ImageMetadataFlashDidNotFire"));
        if ((flags & 0x18) == 0x18)
            parts.Add(UiStrings.Get("ImageMetadataFlashAuto"));
        if ((flags & 0x40) != 0)
            parts.Add(UiStrings.Get("ImageMetadataFlashRedEyeReduction"));
        if ((flags & 0x6) == 0x4)
            parts.Add(UiStrings.Get("ImageMetadataFlashReturnDetected"));
        else if ((flags & 0x6) == 0x6)
            parts.Add(UiStrings.Get("ImageMetadataFlashReturnNotDetected"));
        return string.Join(UiStrings.Get("ImageMetadataValueSeparator"), parts);
    }

    private static string? FormatLocation(double? latitude, double? longitude)
        => latitude is { } lat && longitude is { } lon ? $"{lat:0.#####}, {lon:0.#####}" : null;
}
