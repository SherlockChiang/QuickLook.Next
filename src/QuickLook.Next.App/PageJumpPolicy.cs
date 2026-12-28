namespace QuickLook.Next.App;

internal static class PageJumpPolicy
{
    // One-based input, zero-based presenters. Reject an invalid number rather than navigating
    // to an unrelated page. Accept full-width digits entered with a Chinese IME.
    public static int? Target(string text, int pageCount)
    {
        if (pageCount <= 0)
            return null;
        long number = 0;
        foreach (char c in text.AsSpan().Trim())
        {
            int digit = c is >= '０' and <= '９' ? c - '０' : c - '0';
            if (digit is < 0 or > 9)
                return null;
            number = number * 10 + digit;
            if (number > pageCount)
                return null;
        }
        return number > 0 ? (int)number - 1 : null;
    }
}
