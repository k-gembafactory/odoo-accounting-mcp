using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Payments;

public sealed record BankLineSearch(string? Journal = null, DateOnly? DateFrom = null, DateOnly? DateTo = null, string? Text = null, decimal? Amount = null, bool? Reconciled = null);

public sealed record BankLineSummary(int Id, string Journal, string Date, string Label, string? Reference, string Amount, string? Partner, bool Reconciled, string? Statement);

public sealed record BankLineSearchResult(int Total, IReadOnlyList<BankLineSummary> Lines);

public sealed record PaymentSearch(int? PartnerId = null, string? Journal = null, decimal? Amount = null, DateOnly? DateFrom = null, DateOnly? DateTo = null, bool? Matched = null);

/// <param name="Matched">is_matched: already matched to a bank line.</param>
/// <param name="Documents">The invoices and bills it paid.</param>
public sealed record PaymentLine(int Id, string Name, string Date, string? Journal, string Direction, string Amount, string Currency, string? Memo, string? Partner, string State, bool Matched, IReadOnlyList<string> Documents);

public sealed record PaymentSearchResult(int Total, IReadOnlyList<PaymentLine> Payments);

/// <param name="FirstLine">Date of its first line; null for an empty statement.</param>
public sealed record StatementSummary(int Id, string Name, string? FirstLine, string? LastLine, string Opening, string Closing, int Lines);

/// <param name="Gaps">Each place where a statement does not open at the previous one's closing balance, or months without a statement.</param>
public sealed record JournalStatementStatus(string Journal, string Currency, IReadOnlyList<StatementSummary> Statements, IReadOnlyList<string> Gaps, string? LastLineDate, int Unreconciled);

public sealed record StatementStatusResult(IReadOnlyList<JournalStatementStatus> Journals);

/// <summary>Read-only lookups for bank work: statement lines, payments and statement continuity.</summary>
public sealed class BankQueryService(OdooClient odoo)
{
    public const int MaxResults = 200;

    private static readonly string[] _lineFields = ["journal_id", "date", "payment_ref", "ref", "amount", "partner_id", "is_reconciled", "statement_id"];
    private static readonly string[] _paymentFields = ["name", "date", "journal_id", "payment_type", "amount", "currency_id", "memo", "partner_id", "state", "is_matched", "reconciled_invoice_ids", "reconciled_bill_ids"];
    private static readonly string[] _nameField = ["name"];
    private static readonly string[] _statementFields = ["name", "journal_id", "balance_start", "balance_end_real"];
    private static readonly string[] _groupByStatement = ["statement_id"];
    private static readonly string[] _groupByJournal = ["journal_id"];
    private static readonly string[] _lineAggregates = ["date:min", "date:max", "__count"];
    private static readonly string[] _countAggregate = ["__count"];

    public async Task<BankLineSearchResult> SearchLinesAsync(BankLineSearch search, CancellationToken cancellationToken)
    {
        var journals = new BankJournals(odoo);
        var all = await journals.AllAsync(cancellationToken);
        var domain = new List<object> { new object[] { "journal_id", "in", search.Journal is null
            ? all.Where(j => j.Type == "bank").Select(j => j.Id).ToArray()
            : [(await journals.FindAsync(search.Journal, cancellationToken)).Id] } };
        AddDates(domain, "date", search.DateFrom, search.DateTo);
        if (!string.IsNullOrWhiteSpace(search.Text))
        {
            domain.AddRange(["|", new object[] { "payment_ref", "ilike", search.Text.Trim() }, new object[] { "ref", "ilike", search.Text.Trim() }]);
        }

        if (search.Amount is { } amount)
        {
            domain.AddRange(["|", new object[] { "amount", "=", Math.Abs(amount) }, new object[] { "amount", "=", -Math.Abs(amount) }]);
        }

        if (search.Reconciled is { } reconciled)
        {
            domain.Add(new object[] { "is_reconciled", "=", reconciled });
        }

        var count = await odoo.CallAsync("account.bank.statement.line", "search_count", null, new { domain }, cancellationToken);
        var records = await odoo.CallAsync("account.bank.statement.line", "search_read", null,
            new { domain, fields = _lineFields, limit = MaxResults, order = "date desc, id desc" }, cancellationToken);
        var currencies = all.ToDictionary(j => j.Id, j => j.Currency);
        return new BankLineSearchResult(count.GetInt32(), [.. records.EnumerateArray().Select(l => new BankLineSummary(
            OdooJson.Number(l, "id"),
            OdooJson.ManyToOneName(l, "journal_id") ?? string.Empty,
            OdooJson.Text(l, "date") ?? string.Empty,
            OdooJson.Text(l, "payment_ref") ?? string.Empty,
            OdooJson.Text(l, "ref"),
            ProposalRun.Money(OdooMoney.Read(l, "amount"), currencies.GetValueOrDefault(OdooJson.ManyToOneId(l, "journal_id") ?? 0) ?? "TND"),
            OdooJson.ManyToOneName(l, "partner_id"),
            OdooJson.Flag(l, "is_reconciled"),
            OdooJson.ManyToOneName(l, "statement_id")))]);
    }

    public async Task<PaymentSearchResult> SearchPaymentsAsync(PaymentSearch search, CancellationToken cancellationToken)
    {
        var domain = new List<object> { new object[] { "state", "!=", "draft" } };
        if (search.PartnerId is { } partner)
        {
            domain.Add(new object[] { "partner_id", "=", partner });
        }

        if (search.Journal is { } journal)
        {
            domain.Add(new object[] { "journal_id", "=", (await new BankJournals(odoo).FindAsync(journal, cancellationToken)).Id });
        }

        if (search.Amount is { } amount)
        {
            domain.Add(new object[] { "amount", "=", Math.Abs(amount) });
        }

        AddDates(domain, "date", search.DateFrom, search.DateTo);
        if (search.Matched is { } matched)
        {
            domain.Add(new object[] { "is_matched", "=", matched });
        }

        var count = await odoo.CallAsync("account.payment", "search_count", null, new { domain }, cancellationToken);
        var payments = await odoo.CallAsync("account.payment", "search_read", null,
            new { domain, fields = _paymentFields, limit = MaxResults, order = "date desc, id desc" }, cancellationToken);
        var documentIds = payments.EnumerateArray().SelectMany(p => Ids(p, "reconciled_invoice_ids").Concat(Ids(p, "reconciled_bill_ids"))).Distinct().ToArray();
        var names = await NamesAsync(documentIds, cancellationToken);
        return new PaymentSearchResult(count.GetInt32(), [.. payments.EnumerateArray().Select(p =>
        {
            var currency = OdooJson.ManyToOneName(p, "currency_id") ?? "TND";
            return new PaymentLine(
                OdooJson.Number(p, "id"),
                OdooJson.Text(p, "name") ?? string.Empty,
                OdooJson.Text(p, "date") ?? string.Empty,
                OdooJson.ManyToOneName(p, "journal_id"),
                OdooJson.Text(p, "payment_type") ?? string.Empty,
                ProposalRun.Money(OdooMoney.Read(p, "amount"), currency),
                currency,
                OdooJson.Text(p, "memo"),
                OdooJson.ManyToOneName(p, "partner_id"),
                OdooJson.Text(p, "state") ?? string.Empty,
                OdooJson.Flag(p, "is_matched"),
                [.. Ids(p, "reconciled_invoice_ids").Concat(Ids(p, "reconciled_bill_ids")).Select(id => names.GetValueOrDefault(id) ?? id.ToString(CultureInfo.InvariantCulture))]);
        })]);
    }

    /// <summary>Per bank journal: its statements in order, breaks in the balance chain, missing months, the last line and the unreconciled count.</summary>
    public async Task<StatementStatusResult> StatementStatusAsync(CancellationToken cancellationToken)
    {
        var banks = (await new BankJournals(odoo).AllAsync(cancellationToken)).Where(j => j.Type == "bank").ToList();
        var statements = await odoo.CallAsync("account.bank.statement", "search_read", null,
            new { domain = new object[] { new object[] { "journal_id", "in", banks.Select(j => j.Id).ToArray() } }, fields = _statementFields }, cancellationToken);
        var periods = await StatementPeriodsAsync(cancellationToken);
        var unreconciled = await odoo.CallAsync("account.bank.statement.line", "formatted_read_group", null, new
        {
            domain = new object[] { new object[] { "is_reconciled", "=", false } },
            groupby = _groupByJournal,
            aggregates = _countAggregate,
        }, cancellationToken);
        return new StatementStatusResult([.. banks.Select(journal =>
        {
            var own = statements.EnumerateArray().Where(s => OdooJson.ManyToOneId(s, "journal_id") == journal.Id)
                .Select(s => Summary(s, periods, journal.Currency))
                .OrderBy(s => s.FirstLine ?? "9999").ThenBy(s => s.Id).ToList();
            var count = unreconciled.EnumerateArray().Where(g => OdooJson.ManyToOneId(g, "journal_id") == journal.Id).Select(g => OdooJson.Number(g, "__count")).FirstOrDefault();
            return new JournalStatementStatus(journal.Name, journal.Currency, own, Gaps(own, journal.Currency), own.Select(s => s.LastLine).Where(d => d is not null).Max(), count);
        })]);
    }

    /// <summary>
    /// The opening balance of a journal's newest statement before <paramref name="before"/>'s first line, compared with
    /// <paramref name="opening"/>: "continuous", the break, or null when there is no earlier statement.
    /// </summary>
    public async Task<string?> ContinuityAsync(BankJournal journal, int statementId, decimal opening, CancellationToken cancellationToken)
    {
        var status = await StatementStatusAsync(cancellationToken);
        var own = status.Journals.FirstOrDefault(j => j.Journal == journal.Name)?.Statements ?? [];
        var index = own.ToList().FindIndex(s => s.Id == statementId);
        if (index <= 0)
        {
            return null;
        }

        var previous = own[index - 1];
        var openingText = ProposalRun.Money(opening, journal.Currency);
        return previous.Closing == openingText
            ? $"continuous: {previous.Name} closed at {previous.Closing}, this statement opens at {openingText}"
            : $"break: {previous.Name} closed at {previous.Closing} but this statement opens at {openingText}; a statement or line is missing between them";
    }

    private static StatementSummary Summary(JsonElement statement, Dictionary<int, (string? First, string? Last, int Count)> periods, string currency)
    {
        var id = OdooJson.Number(statement, "id");
        var (first, last, count) = periods.GetValueOrDefault(id);
        return new StatementSummary(id, OdooJson.Text(statement, "name") ?? string.Empty, first, last,
            ProposalRun.Money(OdooMoney.Read(statement, "balance_start"), currency), ProposalRun.Money(OdooMoney.Read(statement, "balance_end_real"), currency), count);
    }

    private static List<string> Gaps(List<StatementSummary> statements, string currency)
    {
        var gaps = new List<string>();
        for (var i = 1; i < statements.Count; i++)
        {
            var (previous, next) = (statements[i - 1], statements[i]);
            if (previous.Closing != next.Opening)
            {
                gaps.Add($"{previous.Name} closes at {previous.Closing} {currency}, {next.Name} opens at {next.Opening} {currency}");
            }

            if (Month(previous.LastLine) is { } end && Month(next.FirstLine) is { } start && start > end.AddMonths(1))
            {
                gaps.Add($"no statement between {end.AddMonths(1):MM/yyyy} and {start.AddMonths(-1):MM/yyyy}");
            }
        }

        return gaps;
    }

    private async Task<Dictionary<int, (string? First, string? Last, int Count)>> StatementPeriodsAsync(CancellationToken cancellationToken)
    {
        var groups = await odoo.CallAsync("account.bank.statement.line", "formatted_read_group", null, new
        {
            domain = new object[] { new object[] { "statement_id", "!=", false } },
            groupby = _groupByStatement,
            aggregates = _lineAggregates,
        }, cancellationToken);
        return groups.EnumerateArray().ToDictionary(
            g => OdooJson.ManyToOneId(g, "statement_id") ?? 0,
            g => (OdooJson.Text(g, "date:min"), OdooJson.Text(g, "date:max"), OdooJson.Number(g, "__count")));
    }

    private async Task<Dictionary<int, string>> NamesAsync(int[] ids, CancellationToken cancellationToken)
    {
        if (ids.Length == 0)
        {
            return [];
        }

        var moves = await odoo.CallAsync("account.move", "search_read", null,
            new { domain = new object[] { new object[] { "id", "in", ids } }, fields = _nameField }, cancellationToken);
        return moves.EnumerateArray().ToDictionary(m => OdooJson.Number(m, "id"), m => OdooJson.Text(m, "name") ?? string.Empty);
    }

    private static void AddDates(List<object> domain, string field, DateOnly? from, DateOnly? to)
    {
        if (from is { } start && to is { } end && start > end)
        {
            throw new McpException("dateFrom is after dateTo");
        }

        if (from is { } f)
        {
            domain.Add(new object[] { field, ">=", f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
        }

        if (to is { } t)
        {
            domain.Add(new object[] { field, "<=", t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
        }
    }

    private static DateOnly? Month(string? date) =>
        DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? new DateOnly(d.Year, d.Month, 1) : null;

    private static IEnumerable<int> Ids(JsonElement record, string field) =>
        record.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetInt32())
            : [];
}
