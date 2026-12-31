using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Receivables;

/// <summary>Unpaid customer invoices, partner balances and aged receivables.</summary>
public sealed class ReceivableService(OdooClient odoo, TimeProvider clock)
{
    /// <summary>Tunisia is UTC+1 all year (no daylight saving since 2009); "today" means today there.</summary>
    public static readonly TimeSpan TunisOffset = TimeSpan.FromHours(1);

    public const int MaxUnpaid = 200;

    private static readonly string[] _moveFields = ["name", "partner_id", "invoice_date_due", "currency_id", "amount_residual", "payment_state"];
    private static readonly string[] _balanceFields = ["balance", "company_currency_id"];
    private static readonly string[] _openLineFields = ["partner_id", "date", "date_maturity", "amount_residual", "company_currency_id"];
    private static readonly string[] _currencyFields = ["name", "decimal_places"];
    private static readonly string[] _nameField = ["name"];

    public DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TunisOffset).DateTime);

    public async Task<UnpaidInvoicesResult> UnpaidAsync(int? partnerId, CancellationToken cancellationToken)
    {
        var domain = new List<object>
        {
            new object[] { "move_type", "=", "out_invoice" },
            new object[] { "state", "=", "posted" },
            new object[] { "amount_residual", ">", 0 },
        };
        if (partnerId is { } id)
        {
            domain.Add(new object[] { "partner_id", "child_of", id });
        }

        var moves = await odoo.CallAsync("account.move", "search_read", null,
            new { domain, fields = _moveFields, limit = MaxUnpaid, order = "invoice_date_due asc, id asc" }, cancellationToken);
        var currencies = moves.EnumerateArray().Select(m => OdooJson.ManyToOneName(m, "currency_id") ?? string.Empty).Distinct().ToList();
        var decimals = currencies.Count == 0 ? [] : await DecimalsAsync(currencies, cancellationToken);

        var today = Today;
        var invoices = moves.EnumerateArray().Select(m =>
        {
            var currency = OdooJson.ManyToOneName(m, "currency_id") ?? string.Empty;
            var due = OdooJson.Text(m, "invoice_date_due");
            return (Move: m, Currency: currency, Due: due, Residual: OdooMoney.Read(m, "amount_residual"));
        }).Select(x => new UnpaidInvoice(
            OdooJson.Number(x.Move, "id"),
            OdooJson.Text(x.Move, "name"),
            OdooJson.ManyToOneId(x.Move, "partner_id"),
            OdooJson.ManyToOneName(x.Move, "partner_id"),
            x.Due,
            x.Currency,
            OdooMoney.Format(x.Residual, decimals.GetValueOrDefault(x.Currency, 2)),
            OdooJson.Text(x.Move, "payment_state") ?? string.Empty,
            x.Due is null ? 0 : today.DayNumber - ParseDate(x.Due).DayNumber)).OrderByDescending(i => i.DaysOverdue).ToList();

        var totals = moves.EnumerateArray()
            .GroupBy(m => OdooJson.ManyToOneName(m, "currency_id") ?? string.Empty)
            .ToDictionary(g => g.Key, g => OdooMoney.Format(g.Sum(m => OdooMoney.Read(m, "amount_residual")), decimals.GetValueOrDefault(g.Key, 2)));
        var message = invoices.Count == 0 ? "No unpaid customer invoices"
            : invoices.Count == MaxUnpaid ? $"Showing the {MaxUnpaid} oldest due; filter by partner to see the others" : null;
        return new UnpaidInvoicesResult(Iso(today), invoices, totals, message);
    }

    /// <summary>Sum of posted receivable lines up to the date: what Odoo's partner ledger shows.</summary>
    public async Task<PartnerBalance> BalanceAsync(int partnerId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        var partner = await PartnerNameAsync(partnerId, cancellationToken);
        var date = asOf ?? Today;
        var lines = await odoo.CallAsync("account.move.line", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "account_type", "=", "asset_receivable" },
                new object[] { "parent_state", "=", "posted" },
                new object[] { "partner_id", "child_of", partnerId },
                new object[] { "date", "<=", Iso(date) },
            },
            fields = _balanceFields,
        }, cancellationToken);
        var (currency, decimals) = await CompanyCurrencyAsync(lines, cancellationToken);
        var balance = lines.EnumerateArray().Sum(l => OdooMoney.Read(l, "balance"));
        return new PartnerBalance(partnerId, partner, Iso(date), currency, OdooMoney.Format(balance, decimals));
    }

    /// <summary>Open (unreconciled) receivable residuals by days past their due date, as of today.</summary>
    public Task<AgedReceivables> AgedAsync(CancellationToken cancellationToken) =>
        AgedAsync("asset_receivable", 1m, "No open customer receivables", cancellationToken);

    /// <summary>
    /// Open (unreconciled) payable residuals by days past their due date, as of today, shown as
    /// positive amounts owed; a supplier refund reduces its bucket.
    /// </summary>
    public Task<AgedReceivables> AgedPayablesAsync(CancellationToken cancellationToken) =>
        AgedAsync("liability_payable", -1m, "Nothing owed to suppliers", cancellationToken);

    /// <param name="sign">1 for receivables; -1 for payables, whose residuals are credits.</param>
    private async Task<AgedReceivables> AgedAsync(string accountType, decimal sign, string emptyMessage, CancellationToken cancellationToken)
    {
        var lines = await odoo.CallAsync("account.move.line", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "account_type", "=", accountType },
                new object[] { "parent_state", "=", "posted" },
                new object[] { "reconciled", "=", false },
                new object[] { "amount_residual", "!=", 0 },
            },
            fields = _openLineFields,
        }, cancellationToken);
        var (currency, decimals) = await CompanyCurrencyAsync(lines, cancellationToken);
        var today = Today;

        var rows = lines.EnumerateArray()
            .GroupBy(l => (Id: OdooJson.ManyToOneId(l, "partner_id"), Name: OdooJson.ManyToOneName(l, "partner_id") ?? "(no partner)"))
            .Select(g => Row(g.Key.Id, g.Key.Name, g.Select(l => (Age(l, today), sign * OdooMoney.Read(l, "amount_residual")))))
            .OrderByDescending(r => r.Total)
            .ToList();
        var totals = Row(null, "Total", rows.SelectMany(r => r.Amounts));
        return new AgedReceivables(Iso(today), currency, [.. rows.Select(r => r.Format(decimals))], totals.Format(decimals),
            rows.Count == 0 ? emptyMessage : null);
    }

    private static int Age(JsonElement line, DateOnly today)
    {
        var due = OdooJson.Text(line, "date_maturity") ?? OdooJson.Text(line, "date");
        return due is null ? 0 : today.DayNumber - ParseDate(due).DayNumber;
    }

    private static Buckets Row(int? partnerId, string partner, IEnumerable<(int Age, decimal Amount)> items)
    {
        var list = items.ToList();
        return new Buckets(partnerId, partner, list);
    }

    private async Task<string> PartnerNameAsync(int partnerId, CancellationToken cancellationToken)
    {
        var partners = await odoo.CallAsync("res.partner", "search_read", null,
            new { domain = new object[] { new object[] { "id", "=", partnerId } }, fields = _nameField }, cancellationToken);
        return partners.GetArrayLength() == 1
            ? OdooJson.Text(partners[0], "name") ?? string.Empty
            : throw new McpException($"No partner with id {partnerId}");
    }

    /// <summary>Receivable lines carry the company currency; with no lines, TND is assumed.</summary>
    private async Task<(string Currency, int Decimals)> CompanyCurrencyAsync(JsonElement lines, CancellationToken cancellationToken)
    {
        var currency = lines.EnumerateArray().Select(l => OdooJson.ManyToOneName(l, "company_currency_id")).FirstOrDefault(c => c is not null) ?? "TND";
        var decimals = await DecimalsAsync([currency], cancellationToken);
        return (currency, decimals.GetValueOrDefault(currency, 3));
    }

    private async Task<Dictionary<string, int>> DecimalsAsync(IReadOnlyList<string> currencies, CancellationToken cancellationToken)
    {
        var records = await odoo.CallAsync("res.currency", "search_read", null,
            new { domain = new object[] { new object[] { "name", "in", currencies } }, fields = _currencyFields }, cancellationToken);
        return records.EnumerateArray().ToDictionary(r => OdooJson.Text(r, "name") ?? string.Empty, r => OdooJson.Number(r, "decimal_places"));
    }

    private static DateOnly ParseDate(string value) => DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record Buckets(int? PartnerId, string Partner, IReadOnlyList<(int Age, decimal Amount)> Amounts)
    {
        public decimal Total => Amounts.Sum(a => a.Amount);

        public AgedPartner Format(int decimals) => new(
            PartnerId,
            Partner,
            Sum(age => age <= 0, decimals),
            Sum(age => age is >= 1 and <= 30, decimals),
            Sum(age => age is >= 31 and <= 60, decimals),
            Sum(age => age is >= 61 and <= 90, decimals),
            Sum(age => age > 90, decimals),
            OdooMoney.Format(Total, decimals));

        private string Sum(Func<int, bool> inBucket, int decimals) =>
            OdooMoney.Format(Amounts.Where(a => inBucket(a.Age)).Sum(a => a.Amount), decimals);
    }
}
