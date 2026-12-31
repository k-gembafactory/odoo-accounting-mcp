using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Payments;

/// <summary>One line of a bank statement, as read from the bank's file.</summary>
public sealed record StatementLineInput(
    [property: Description("Booking date (Date / التاريخ), YYYY-MM-DD.")] DateOnly Date,
    [property: Description("Label (Libellé de l'opération / Description), as printed.")] string Label,
    [property: Description("Bank reference (Référence), e.g. FT26273000000002\\TRT; null if none.")] string? Reference,
    [property: Description("Value date (Date de valeur), YYYY-MM-DD; null if none.")] DateOnly? ValueDate,
    [property: Description("Signed amount: credit positive, debit negative.")] decimal Amount,
    [property: Description("Optional: who the line is with, e.g. the merchant from the card extract for an old-format 'ACHAT TPE A L ETRANGE' line. Sets the line's partner when exactly one partner has this name; the printed label is kept.")] string? PartnerHint = null,
    [property: Description("Optional: a note kept on the line (its entry's internal note); the printed label is kept.")] string? Narration = null);

/// <param name="Account">The statement's IBAN or card number (or the journal's name or code).</param>
/// <param name="OpeningBalance">Opening balance (Solde au …); null with ClosingBalance for a card extract, which has none.</param>
public sealed record StatementImport(string Account, IReadOnlyList<StatementLineInput> Lines, decimal? OpeningBalance, decimal? ClosingBalance, string? Name = null);

/// <param name="StatementId">The statement created, or null when lines were added on their own (no balances, or some already imported).</param>
/// <param name="JournalBalance">The bank account's balance in the books after the import (posted items, journal currency): compare it with the bank's.</param>
public sealed record StatementImportResult(string Journal, int? StatementId, int Created, int AlreadyImported, string BalanceCheck, string JournalBalance, string Message)
{
    /// <summary>The previous statement's closing balance against this one's opening; null when there is no earlier statement or nothing was created.</summary>
    public string? Continuity { get; init; }
}

/// <summary>
/// Imports a bank statement read by Claude (monthly PDF, card extract, CSV). With both
/// balances, opening + lines must equal closing or nothing is imported: that is what stops a
/// misread line reaching the books. Lines already in the journal (same date, amount, reference
/// and label, counted: two identical lines in one statement are two lines) are skipped.
/// </summary>
public sealed class StatementImportService(OdooClient odoo)
{
    private static readonly string[] _lineFields = ["date", "amount", "ref", "payment_ref"];
    private static readonly string[] _groupByAccount = ["account_id"];
    private static readonly string[] _sumBalance = ["balance:sum"];
    private static readonly string[] _sumAmountCurrency = ["amount_currency:sum"];
    private static readonly string[] _currencyFields = ["name", "decimal_places"];
    private static readonly string[] _partnerFields = ["name"];

    public async Task<StatementImportResult> ImportAsync(StatementImport request, CancellationToken cancellationToken)
    {
        Validate(request);
        var journal = await new BankJournals(odoo).FindAsync(request.Account, cancellationToken);
        var decimals = await DecimalsAsync(journal.Currency, cancellationToken);
        var balanceCheck = CheckBalances(request, decimals);

        var first = request.Lines.Min(l => l.Date);
        var last = request.Lines.Max(l => l.Date);
        var existing = await ExistingKeysAsync(journal.Id, first, last, decimals, cancellationToken);
        var fresh = request.Lines.Where(l => !Consume(existing, Key(l.Date, l.Amount, l.Reference, l.Label, decimals))).ToList();
        var already = request.Lines.Count - fresh.Count;

        if (fresh.Count == 0)
        {
            return new StatementImportResult(journal.Name, null, 0, already, balanceCheck,
                await JournalBalanceAsync(journal, decimals, cancellationToken),
                $"All {already} lines were already imported; nothing was created");
        }

        // Always one statement created with its lines, in one Odoo transaction. Lines are never
        // created on their own: account_reconcile_oca renames that create's parameter.
        decimal opening, closing;
        if (already == 0 && request.OpeningBalance is { } givenOpening && request.ClosingBalance is { } givenClosing)
        {
            (opening, closing) = (givenOpening, givenClosing);
        }
        else
        {
            // No balances (card extract) or some lines already in: follow the journal's own balance.
            opening = await JournalBalanceValueAsync(journal, cancellationToken);
            closing = opening + fresh.Sum(l => l.Amount);
        }

        {
            var created = await odoo.CallAsync("account.bank.statement", "create", null, new
            {
                vals_list = new[]
                {
                    new
                    {
                        name = string.IsNullOrWhiteSpace(request.Name) ? $"{journal.Name} {Dmy(first)} – {Dmy(last)}" : request.Name.Trim(),
                        journal_id = journal.Id,
                        date = Iso(last),
                        balance_start = opening,
                        balance_end_real = closing,
                        line_ids = await LineCommandsAsync(fresh, journal.Id, cancellationToken),
                    },
                },
            }, cancellationToken);
            var statementId = created.GetArrayLength() == 1 ? created[0].GetInt32() : throw new OdooRequestException("Odoo's account.bank.statement.create returned no single id");

            var message = already == 0
                ? $"Imported {fresh.Count} lines into {journal.Name}"
                : $"Imported {fresh.Count} new lines into {journal.Name}; {already} were already imported";
            return new StatementImportResult(journal.Name, statementId, fresh.Count, already, balanceCheck,
                await JournalBalanceAsync(journal, decimals, cancellationToken), message)
            {
                Continuity = request.OpeningBalance is null ? null : await new BankQueryService(odoo).ContinuityAsync(journal, statementId, opening, cancellationToken),
            };
        }
    }

    private async Task<object[]> LineCommandsAsync(List<StatementLineInput> lines, int journalId, CancellationToken cancellationToken)
    {
        var commands = new List<object>();
        foreach (var line in lines)
        {
            var values = LineValues(line, journalId);
            if (!string.IsNullOrWhiteSpace(line.PartnerHint))
            {
                values["partner_name"] = line.PartnerHint.Trim();
                if (await PartnerIdAsync(line.PartnerHint.Trim(), cancellationToken) is { } partnerId)
                {
                    values["partner_id"] = partnerId;
                }
            }

            if (!string.IsNullOrWhiteSpace(line.Narration))
            {
                values["narration"] = line.Narration.Trim();
            }

            commands.Add(new object[] { 0, 0, values });
        }

        return [.. commands];
    }

    /// <summary>The partner of exactly this name (case ignored), or null when none or several.</summary>
    private async Task<int?> PartnerIdAsync(string name, CancellationToken cancellationToken)
    {
        var partners = await odoo.CallAsync("res.partner", "search_read", null,
            new { domain = new object[] { new object[] { "name", "=ilike", name } }, fields = _partnerFields, limit = 2 }, cancellationToken);
        return partners.GetArrayLength() == 1 ? OdooJson.Number(partners[0], "id") : null;
    }

    private static Dictionary<string, object> LineValues(StatementLineInput line, int journalId)
    {
        var values = new Dictionary<string, object>
        {
            ["journal_id"] = journalId,
            ["date"] = Iso(line.Date),
            ["payment_ref"] = line.Label.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(line.Reference))
        {
            values["ref"] = line.Reference.Trim();
        }

        values["amount"] = line.Amount;
        if (line.ValueDate is { } valueDate)
        {
            values["transaction_details"] = new { value_date = Iso(valueDate) };
        }

        return values;
    }

    private static void Validate(StatementImport request)
    {
        if (request.Lines.Count == 0)
        {
            throw new McpException("A statement needs at least one line");
        }

        if (request.OpeningBalance.HasValue != request.ClosingBalance.HasValue)
        {
            throw new McpException("Give both the opening and the closing balance, or neither (card extracts have none)");
        }

        for (var i = 0; i < request.Lines.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(request.Lines[i].Label))
            {
                throw new McpException($"Line {i + 1}: a label is required");
            }

            if (request.Lines[i].Amount == 0)
            {
                throw new McpException($"Line {i + 1}: the amount cannot be 0");
            }
        }
    }

    private static string CheckBalances(StatementImport request, int decimals)
    {
        if (request.OpeningBalance is not { } opening || request.ClosingBalance is not { } closing)
        {
            return "not possible: no opening or closing balance given; compare the journal balance with the card's";
        }

        var lines = request.Lines.Sum(l => l.Amount);
        var expected = Math.Round(opening + lines, decimals, MidpointRounding.AwayFromZero);
        if (expected != Math.Round(closing, decimals, MidpointRounding.AwayFromZero))
        {
            throw new McpException($"Opening {Money(opening, decimals)} + lines {Money(lines, decimals)} = {Money(expected, decimals)}, " +
                $"but the closing balance is {Money(closing, decimals)} (difference {Money(Math.Abs(closing - expected), decimals)}); " +
                "nothing was imported. Check the lines against the statement.");
        }

        return $"passed: {Money(opening, decimals)} + {Money(lines, decimals)} = {Money(closing, decimals)}";
    }

    /// <summary>Takes one occurrence of the key; false when none is left (the line is new).</summary>
    private static bool Consume(Dictionary<string, int> existing, string key)
    {
        var count = existing.GetValueOrDefault(key);
        if (count == 0)
        {
            return false;
        }

        existing[key] = count - 1;
        return true;
    }

    /// <summary>How many lines of each key the journal already has over the period.</summary>
    private async Task<Dictionary<string, int>> ExistingKeysAsync(int journalId, DateOnly first, DateOnly last, int decimals, CancellationToken cancellationToken)
    {
        var lines = await odoo.CallAsync("account.bank.statement.line", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "journal_id", "=", journalId },
                new object[] { "date", ">=", Iso(first) },
                new object[] { "date", "<=", Iso(last) },
            },
            fields = _lineFields,
        }, cancellationToken);
        return lines.EnumerateArray().Select(l => Key(
                DateOnly.ParseExact(OdooJson.Text(l, "date") ?? "1900-01-01", "yyyy-MM-dd", CultureInfo.InvariantCulture),
                OdooMoney.Read(l, "amount"),
                OdooJson.Text(l, "ref"),
                OdooJson.Text(l, "payment_ref") ?? string.Empty,
                decimals))
            .GroupBy(k => k)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    private static string Key(DateOnly date, decimal amount, string? reference, string label, int decimals) =>
        $"{Iso(date)}|{Money(amount, decimals)}|{reference?.Trim()}|{label.Trim()}";

    private async Task<string> JournalBalanceAsync(BankJournal journal, int decimals, CancellationToken cancellationToken) =>
        Money(await JournalBalanceValueAsync(journal, cancellationToken), decimals);

    /// <summary>Posted items on the journal's bank account: in its own currency for a foreign-currency journal.</summary>
    private async Task<decimal> JournalBalanceValueAsync(BankJournal journal, CancellationToken cancellationToken)
    {
        if (journal.LedgerAccountId is not { } accountId)
        {
            return 0m;
        }

        var aggregate = journal.CurrencyId is null ? "balance:sum" : "amount_currency:sum";
        var groups = await odoo.CallAsync("account.move.line", "formatted_read_group", null, new
        {
            domain = new object[] { new object[] { "account_id", "=", accountId }, new object[] { "parent_state", "=", "posted" } },
            groupby = _groupByAccount,
            aggregates = journal.CurrencyId is null ? _sumBalance : _sumAmountCurrency,
        }, cancellationToken);
        return groups.EnumerateArray().Sum(g => OdooMoney.Read(g, aggregate));
    }

    private async Task<int> DecimalsAsync(string currency, CancellationToken cancellationToken)
    {
        var currencies = await odoo.CallAsync("res.currency", "search_read", null,
            new { domain = new object[] { new object[] { "name", "=", currency } }, fields = _currencyFields, limit = 1 }, cancellationToken);
        return currencies.EnumerateArray().Where(c => OdooJson.Text(c, "name") == currency)
            .Select(c => OdooJson.Number(c, "decimal_places")).FirstOrDefault(2);
    }

    private static string Money(decimal amount, int decimals) => OdooMoney.Format(amount, decimals);

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Dmy(DateOnly date) => date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
}
