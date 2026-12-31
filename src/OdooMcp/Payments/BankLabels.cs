using System.Globalization;

namespace OdooMcp.Payments;

/// <summary>A card payment read from its label (e.g. <c>REGLEMENT PAR CARTE BANCAIRE USD 20 LE 01 02 2026 : MERCHANT : 1234567890</c>).</summary>
/// <param name="Amount">In <paramref name="Currency"/>, positive.</param>
/// <param name="Operation">The bank's operation number at the end of the label.</param>
public sealed record CardPayment(string Currency, decimal Amount, DateOnly Date, string Merchant, string? Operation);

/// <summary>Reads labels and references with a bank profile. Pure.</summary>
public static class BankLabels
{
    /// <summary>References shorter than this never match by suffix.</summary>
    private const int _minSuffixLength = 8;

    /// <summary>Upper case, no spaces, without the bank profile's reference suffix (e.g. <c>\TN1</c>, <c>\TRT</c>…); null when empty.</summary>
    public static string? NormalizeReference(string? reference, BankProfile profile)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var compact = string.Concat(reference.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();
        if (profile.ReferenceSuffix is { } suffix)
        {
            compact = suffix.Replace(compact, string.Empty);
        }

        return compact.Length == 0 ? null : compact;
    }

    /// <summary>
    /// The same bank operation: equal normalised references, or one ending with the other when the
    /// shorter has at least 8 characters (some banks' old 8-character references are the tail of their
    /// new <c>FT…</c> references).
    /// </summary>
    public static bool SameOperation(string? a, string? b)
    {
        if (a is null || b is null)
        {
            return false;
        }

        if (a == b)
        {
            return true;
        }

        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return shorter.Length >= _minSuffixLength && longer.EndsWith(shorter, StringComparison.Ordinal);
    }

    /// <summary>The keys a line can be found by on another account: its reference and the operation number at the end of its label.</summary>
    public static IReadOnlyList<string> OperationKeys(BankLine line, BankProfile profile)
    {
        var keys = new List<string>();
        if (NormalizeReference(line.Reference, profile) is { } reference)
        {
            keys.Add(reference);
        }

        if (profile.OperationNumber?.Match(line.Label) is { Success: true } match)
        {
            keys.Add(match.Groups["number"].Value);
        }

        return keys;
    }

    public static bool ShareOperation(BankLine a, BankLine b, BankProfile profile) =>
        OperationKeys(a, profile).Any(x => OperationKeys(b, profile).Any(y => SameOperation(x, y)));

    /// <summary>Whether a payment's memo or name mentions a normalised bank reference (spaces and case ignored).</summary>
    public static bool MentionsReference(string? text, string? normalizedReference)
    {
        if (string.IsNullOrWhiteSpace(text) || normalizedReference is null || normalizedReference.Length < 4)
        {
            return false;
        }

        var compact = string.Concat(text.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();
        return compact.Contains(normalizedReference, StringComparison.Ordinal);
    }

    /// <summary>Parses a card payment label with the bank profile's pattern, or null.</summary>
    public static CardPayment? ParseCardPayment(string label, BankProfile profile)
    {
        var match = profile.CardPayment?.Match(label.Trim());
        if (match is null || !match.Success
            || !decimal.TryParse(match.Groups["amount"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)
            || !DateOnly.TryParseExact($"{match.Groups["year"].Value}-{match.Groups["month"].Value}-{match.Groups["day"].Value}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return null;
        }

        var operation = match.Groups["operation"].Success ? match.Groups["operation"].Value : null;
        return new CardPayment(match.Groups["currency"].Value.ToUpperInvariant(), amount, date, match.Groups["merchant"].Value.Trim(), operation);
    }

    /// <summary>A commission including VAT, split: <c>round(amount / (1 + rate))</c> is the fee, the rest the VAT.</summary>
    public static (decimal Fee, decimal Vat) SplitVat(decimal amount, decimal vatRate, int decimals)
    {
        var fee = Math.Round(amount / (1 + vatRate), decimals, MidpointRounding.AwayFromZero);
        return (fee, amount - fee);
    }

    /// <summary>Whether a partner's name is the one an alias names: equal, or starting with it (case and punctuation ignored).</summary>
    public static bool PartnerNamed(string? partner, string alias)
    {
        if (partner is null)
        {
            return false;
        }

        var p = Letters(partner);
        var a = Letters(alias);
        return a.Length > 0 && p.StartsWith(a, StringComparison.Ordinal);
    }

    private static string Letters(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToUpperInvariant();
}
