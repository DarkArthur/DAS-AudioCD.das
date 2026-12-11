namespace DiscCheck.Core.Burning;

/// <summary>
/// International Standard Recording Code (ISO 3901): country (2 letters), registrant (3 alphanumerics), year (2 digits),
/// designation (5 digits). Input may contain hyphens, spaces and lower case (v2 Requirement 5.2).
/// </summary>
public static class IsrcCode
{
    public const int Length = 12;

    /// <summary>Normalizes <paramref name="text"/> to 12 upper-case characters; false if the format is not valid.</summary>
    public static bool TryNormalize(string? text, out string normalized)
    {
        normalized = string.Empty;
        if (text is null) return false;
        var chars = text.Where(c => c is not ('-' or ' ')).Select(char.ToUpperInvariant).ToArray();
        if (chars.Length != Length) return false;
        for (int i = 0; i < Length; i++)
        {
            char c = chars[i];
            bool ok = i switch
            {
                < 2 => c is >= 'A' and <= 'Z',
                < 5 => c is >= 'A' and <= 'Z' or >= '0' and <= '9',
                _ => c is >= '0' and <= '9',
            };
            if (!ok) return false;
        }
        normalized = new string(chars);
        return true;
    }

    public static bool IsValid(string? text) => TryNormalize(text, out _);
}

/// <summary>
/// Media Catalog Number: EAN-13 (or UPC-A, 12 digits, which becomes EAN-13 with a leading 0) with check digit
/// (v2 Requirement 5.2). Spaces and hyphens are ignored.
/// </summary>
public static class MediaCatalogNumber
{
    public const int Length = 13;

    public static bool TryNormalize(string? text, out string normalized)
    {
        normalized = string.Empty;
        if (text is null) return false;
        var digits = new string(text.Where(c => c is not ('-' or ' ')).ToArray());
        if (digits.Length == 12) digits = "0" + digits;
        if (digits.Length != Length || !digits.All(char.IsAsciiDigit)) return false;
        if (CheckDigit(digits.AsSpan(0, 12)) != digits[12] - '0') return false;
        normalized = digits;
        return true;
    }

    public static bool IsValid(string? text) => TryNormalize(text, out _);

    /// <summary>EAN-13 check digit of the first 12 digits: weights 1 and 3 alternating from the left.</summary>
    public static int CheckDigit(ReadOnlySpan<char> twelveDigits)
    {
        if (twelveDigits.Length != 12) throw new ArgumentException("Exactly 12 digits are required.", nameof(twelveDigits));
        int sum = 0;
        for (int i = 0; i < 12; i++)
        {
            int d = twelveDigits[i] - '0';
            if (d is < 0 or > 9) throw new ArgumentException("Only digits are allowed.", nameof(twelveDigits));
            sum += i % 2 == 0 ? d : 3 * d;
        }
        return (10 - sum % 10) % 10;
    }
}
