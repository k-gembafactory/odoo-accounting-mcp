using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Payments;

/// <param name="AccountNumber">The bank account's number: an IBAN, or a card number for the prepaid card.</param>
/// <param name="Currency">The journal's currency, or the company's when the journal has none.</param>
/// <param name="LedgerAccountId">The journal's account in the books (default_account_id): its balance is the bank balance.</param>
public sealed record BankJournal(int Id, string Name, string Code, string Type, string Currency, int? CurrencyId, string? AccountNumber, int? LedgerAccountId = null);

/// <summary>The company's bank and cash journals.</summary>
public sealed class BankJournals(OdooClient odoo)
{
    private static readonly string[] _journalFields = ["name", "code", "type", "currency_id", "bank_account_id", "default_account_id"];
    private static readonly string[] _companyFields = ["currency_id"];
    private static readonly string[] _bankAndCash = ["bank", "cash"];

    public async Task<IReadOnlyList<BankJournal>> AllAsync(CancellationToken cancellationToken)
    {
        var journals = await odoo.CallAsync("account.journal", "search_read", null,
            new { domain = new object[] { new object[] { "type", "in", _bankAndCash } }, fields = _journalFields, order = "sequence, id" }, cancellationToken);
        var companies = await odoo.CallAsync("res.company", "search_read", null,
            new { domain = Array.Empty<object>(), fields = _companyFields, limit = 1 }, cancellationToken);
        var companyCurrency = companies.GetArrayLength() == 1 ? OdooJson.ManyToOneName(companies[0], "currency_id") ?? "TND" : "TND";
        return [.. journals.EnumerateArray().Select(j => new BankJournal(
            OdooJson.Number(j, "id"),
            OdooJson.Text(j, "name") ?? string.Empty,
            OdooJson.Text(j, "code") ?? string.Empty,
            OdooJson.Text(j, "type") ?? string.Empty,
            OdooJson.ManyToOneName(j, "currency_id") ?? companyCurrency,
            OdooJson.ManyToOneId(j, "currency_id"),
            Compact(OdooJson.ManyToOneName(j, "bank_account_id")),
            OdooJson.ManyToOneId(j, "default_account_id")))];
    }

    /// <summary>
    /// By name, code, or the journal's bank account number (spaces ignored, case-insensitive). A
    /// national account number (RIB) also finds the journal whose IBAN ends with it.
    /// </summary>
    /// <exception cref="McpException">No bank or cash journal matches.</exception>
    public async Task<BankJournal> FindAsync(string key, CancellationToken cancellationToken)
    {
        var journals = await AllAsync(cancellationToken);
        var wanted = Compact(key);
        return journals.FirstOrDefault(j =>
                string.Equals(j.Name, key.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(j.Code, key.Trim(), StringComparison.OrdinalIgnoreCase)
                || (j.AccountNumber is not null && string.Equals(j.AccountNumber, wanted, StringComparison.OrdinalIgnoreCase)))
            ?? journals.FirstOrDefault(j => EndsWithAccount(j.AccountNumber, key))
            ?? throw new McpException($"No bank or cash journal '{key}' (available: " +
                $"{string.Join(", ", journals.Select(j => j.AccountNumber is null ? j.Name : $"{j.Name} ({j.AccountNumber})"))})");
    }

    /// <summary>The digits of <paramref name="key"/> (at least 10) end the journal's account number: a RIB inside an IBAN.</summary>
    private static bool EndsWithAccount(string? accountNumber, string key)
    {
        var digits = string.Concat(key.Where(char.IsAsciiDigit));
        return accountNumber is not null && digits.Length >= 10
            && string.Concat(accountNumber.Where(char.IsAsciiDigit)).EndsWith(digits, StringComparison.Ordinal);
    }

    internal static string? Compact(string? value) => value is null ? null : string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
}
