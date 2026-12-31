using System.Globalization;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>What the card of a file says, in the language of the App.</summary>
internal sealed record FileCard(
    string Name,
    string Subtitle,
    IReadOnlyList<PreviewDetail> Facts,
    IReadOnlyList<PreviewDetail> Technical,
    bool OffersPrograms,
    bool ShowsLetters);

// The host only says what a file contains. Labels, units, and dates belong to the App.
internal sealed class PreviewCardPolicy(
    Func<string, string> text, Func<string?, string> kindName, Func<long, string> formatBytes)
{
    /// <summary>The facts in view, in the order the native card gives them.</summary>
    private static readonly Dictionary<string, string> FactLabels = new(StringComparer.Ordinal)
    {
        ["publisher"] = "CardPublisher",
        ["version"] = "CardVersion",
        ["architecture"] = "CardArchitecture",
        ["signature"] = "CardSignature",
        ["style"] = "CardFontStyle",
        ["fonts"] = "CardFontCount",
        ["fontFormat"] = "CardFontFormat",
        ["size"] = "PreviewDetailSize",
        ["modified"] = "PreviewDetailModified",
    };

    /// <summary>Terms that only make sense in English are their own label instead.</summary>
    private static readonly Dictionary<string, string> TechnicalLabels = new(StringComparer.Ordinal)
    {
        ["product"] = "CardProduct",
        ["productVersion"] = "CardProductVersion",
        ["fileVersion"] = "CardFileVersion",
        ["originalName"] = "CardOriginalName",
        ["internalName"] = "CardInternalName",
        ["signers"] = "CardSigners",
        ["certificateSubjects"] = "CardCertificateSubjects",
        ["certificateIssuers"] = "CardCertificateIssuers",
        ["collectionFonts"] = "CardCollectionFonts",
        ["fullName"] = "CardFullName",
        ["postScriptName"] = "CardPostScriptName",
        ["glyphs"] = "CardGlyphs",
        ["designer"] = "CardDesigner",
        ["manufacturer"] = "CardManufacturer",
        ["website"] = "CardWebsite",
        ["copyright"] = "CardCopyright",
        ["license"] = "CardLicense",
        ["licenseUrl"] = "CardLicenseUrl",
    };

    public FileCard Describe(PreviewReady ready, string? path)
    {
        PreviewCard card = ready.Card ?? throw new ArgumentException("The preview has no card.", nameof(ready));
        PreviewFact[] facts = [.. card.UsableFacts];
        return new(
            string.IsNullOrWhiteSpace(card.Name)
                ? PreviewMetadata.ResolveTitle(path, ready.Title, ready.Title)
                : PreviewCard.Bounded(card.Name),
            Subtitle(ready.Kind, card.Variant, path, facts),
            [.. facts.Select(Fact).OfType<PreviewDetail>()],
            [.. card.UsableTechnicalFacts.Select(Technical)],
            OffersPrograms: ready.Kind is "unknown" or "binary" or "disk-image",
            ShowsLetters: ready.Kind == "font" && card.LetterSample);
    }

    /// <summary>What sort of file it is. A font with a name in its own script leads with that.</summary>
    private string Subtitle(string kind, string? variant, string? path, PreviewFact[] facts)
    {
        string sort = variant switch
        {
            "application" => text("CardApplication"),
            "consoleApplication" => text("CardConsoleApplication"),
            "library" => text("CardLibrary"),
            "driver" => text("CardDriver"),
            "collection" => text("CardFontCollection"),
            "webFont" => text("CardWebFont"),
            _ when kind is "unknown" or "binary" => ByExtension(path),
            _ => kindName(kind),
        };
        string? ownName = facts.FirstOrDefault(static fact => fact.Id == "localName")?.Value;
        return ownName is null ? sort : Format("CardSubtitleFormat", ownName, sort);
    }

    private string ByExtension(string? path)
    {
        string extension = System.IO.Path.GetExtension(path ?? "").TrimStart('.');
        return extension.Length is 0 or > 12
            ? text("CardUnknownFile")
            : Format("CardUnknownFileFormat", extension.ToUpperInvariant());
    }

    /// <summary>Nothing for a fact or value that the App does not know.</summary>
    private PreviewDetail? Fact(PreviewFact fact)
    {
        if (!FactLabels.TryGetValue(fact.Id, out string? label))
            return null;
        string? value = fact.Id switch
        {
            "architecture" => Architecture(fact.Value),
            "signature" => fact.Value switch
            {
                "present" => text("CardSignaturePresent"),
                "absent" => text("CardSignatureAbsent"),
                _ => null,
            },
            "size" => Number(fact.Value) is { } bytes ? formatBytes(bytes) : null,
            "modified" => Number(fact.Value) is { } seconds ? Date(seconds) : null,
            _ => fact.Value,
        };
        return value is null ? null : new(text(label), value);
    }

    private PreviewDetail Technical(PreviewFact fact)
        => new(
            TechnicalLabels.TryGetValue(fact.Id, out string? label) ? text(label) : fact.Id,
            fact.Id == "glyphs" && Number(fact.Value) is { } glyphs
                ? glyphs.ToString("N0", CultureInfo.CurrentCulture)
                : fact.Value);

    private string Architecture(string machine) => machine switch
    {
        "x64" or "ARM64" => Format("Card64BitFormat", machine),
        "x86" or "ARM" or "ARMv7" => Format("Card32BitFormat", machine),
        _ => machine,
    };

    private static long? Number(string value)
        => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long number) ? number : null;

    private static string? Date(long unixSeconds)
        => unixSeconds is > 0 and <= 253_402_214_400
            ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime.ToString("g", CultureInfo.CurrentCulture)
            : null;

    private string Format(string key, params object[] values)
        => string.Format(CultureInfo.CurrentCulture, text(key), values);
}
