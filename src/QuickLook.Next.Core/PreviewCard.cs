namespace QuickLook.Next.Core;

/// <summary>
/// One thing a file says about itself. The value is the file's own words, or a plain number for the
/// App to format.
/// </summary>
public sealed record PreviewFact(string Id, string Value);

/// <summary>What is known about a file that is shown as one card instead of its content.</summary>
public sealed record PreviewCard(
    string? Name,
    string? Variant,
    bool LetterSample,
    PreviewFact[]? Facts,
    PreviewFact[]? Technical)
{
    public const int MaxFacts = 16;
    public const int MaxTechnicalFacts = 64;
    /// <summary>The native limit, and the mark it ends a cut value with.</summary>
    public const int MaxValueChars = 2_001;

    /// <summary>The facts a card may show, whatever the host sent.</summary>
    public IEnumerable<PreviewFact> UsableFacts => Usable(Facts, MaxFacts);

    public IEnumerable<PreviewFact> UsableTechnicalFacts => Usable(Technical, MaxTechnicalFacts);

    private static IEnumerable<PreviewFact> Usable(PreviewFact[]? facts, int limit)
        => (facts ?? [])
            .Where(static fact => fact is { Id.Length: > 0 and <= 64, Value.Length: > 0 })
            .Take(limit)
            .Select(static fact => fact with { Value = Bounded(fact.Value) });

    /// <summary>Characters outside the basic plane take two chars, so the native limit may double.</summary>
    public static string Bounded(string value)
        => value.Length <= 2 * MaxValueChars ? value : value[..(2 * MaxValueChars)];
}
