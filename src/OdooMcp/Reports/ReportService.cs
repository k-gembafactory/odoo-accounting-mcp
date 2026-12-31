using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Reports;

/// <summary>
/// Trial balance and general ledger from posted journal items, the way Odoo and OCA
/// <c>account_financial_report</c> compute them. Balance-sheet accounts open with their whole
/// history. Income and expense accounts open at the fiscal year start. Earlier years' profit
/// or loss is carried into the undistributed-earnings account. The OCA wizard is not called:
/// its action methods are not on the allowlist.
/// </summary>
public sealed class ReportService(OdooClient odoo)
{
    public const int MaxLedgerLines = 2000;

    private static readonly string[] _groupBy = ["account_id"];
    private static readonly string[] _aggregates = ["debit:sum", "credit:sum", "balance:sum"];
    private static readonly string[] _accountFields = ["code", "name", "include_initial_balance", "account_type"];
    private static readonly string[] _companyFields = ["fiscalyear_last_day", "fiscalyear_last_month", "currency_id"];
    private static readonly string[] _currencyFields = ["name", "decimal_places"];
    private static readonly string[] _idField = ["id"];
    private static readonly string[] _ledgerFields = ["date", "journal_id", "move_id", "partner_id", "name", "debit", "credit", "balance"];

    public async Task<TrialBalance> TrialBalanceAsync(DateOnly from, DateOnly to, string? accountPrefix, CancellationToken cancellationToken)
    {
        RequireOrder(from, to);
        var company = await CompanyAsync(from, cancellationToken);
        var period = await SumsAsync([Posted, Since(from), Until(to)], cancellationToken);
        var before = await SumsAsync([Posted, Before(from)], cancellationToken);
        var yearToDate = company.FiscalYearStart < from ? await SumsAsync([Posted, Since(company.FiscalYearStart), Before(from)], cancellationToken) : [];

        var unaffected = await UnaffectedEarningsAccountAsync(cancellationToken);
        var ids = period.Keys.Concat(before.Keys).Concat(yearToDate.Keys).Append(unaffected ?? 0).Where(id => id > 0).Distinct().ToList();
        var accounts = await AccountsAsync(new object[] { "id", "in", ids }, cancellationToken);

        var opening = new Dictionary<int, decimal>();
        var priorProfit = 0m;
        foreach (var account in accounts.Values)
        {
            var all = before.GetValueOrDefault(account.Id)?.Balance ?? 0m;
            var sinceYearStart = yearToDate.GetValueOrDefault(account.Id)?.Balance ?? 0m;
            opening[account.Id] = account.CarriesHistory ? all : sinceYearStart;
            if (!account.CarriesHistory)
            {
                priorProfit += all - sinceYearStart;
            }
        }

        if (unaffected is { } earnings)
        {
            opening[earnings] = opening.GetValueOrDefault(earnings) + priorProfit;
        }

        var rows = accounts.Values
            .Select(a => (Account: a, Opening: opening.GetValueOrDefault(a.Id), Sums: period.GetValueOrDefault(a.Id) ?? Sums.Zero))
            .Where(r => r.Opening != 0 || r.Sums.Debit != 0 || r.Sums.Credit != 0)
            .Where(r => accountPrefix is null || r.Account.Code.StartsWith(accountPrefix.Trim(), StringComparison.Ordinal))
            .OrderBy(r => r.Account.Code, StringComparer.Ordinal)
            .ToList();

        var d = company.Decimals;
        var lines = rows.Select(r => new TrialBalanceAccount(
            r.Account.Code, r.Account.Name, Money(r.Opening, d), Money(r.Sums.Debit, d), Money(r.Sums.Credit, d),
            Money(r.Opening + r.Sums.Debit - r.Sums.Credit, d))).ToList();
        var totals = new TrialBalanceAccount(
            string.Empty, "Total", Money(rows.Sum(r => r.Opening), d), Money(rows.Sum(r => r.Sums.Debit), d),
            Money(rows.Sum(r => r.Sums.Credit), d), Money(rows.Sum(r => r.Opening + r.Sums.Debit - r.Sums.Credit), d));
        return new TrialBalance(Iso(from), Iso(to), company.Currency, lines, totals);
    }

    /// <param name="accountCode">An account code or its start, e.g. 411 for every 411xxx account.</param>
    public async Task<GeneralLedger> GeneralLedgerAsync(string accountCode, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        RequireOrder(from, to);
        var code = accountCode.Trim();
        var accounts = await AccountsAsync(new object[] { "code", "=like", code + "%" }, cancellationToken);
        if (accounts.Count == 0)
        {
            throw new McpException($"No account with a code starting with {code}");
        }

        var company = await CompanyAsync(from, cancellationToken);
        var ids = accounts.Keys.ToList();
        object[] ofAccounts = ["account_id", "in", ids];
        var before = await SumsAsync([Posted, ofAccounts, Before(from)], cancellationToken);
        var yearToDate = company.FiscalYearStart < from && accounts.Values.Any(a => !a.CarriesHistory)
            ? await SumsAsync([Posted, ofAccounts, Since(company.FiscalYearStart), Before(from)], cancellationToken)
            : [];
        var opening = accounts.Values.Sum(a => (a.CarriesHistory ? before : yearToDate).GetValueOrDefault(a.Id)?.Balance ?? 0m);
        var period = await SumsAsync([Posted, ofAccounts, Since(from), Until(to)], cancellationToken);

        object[] domain = [Posted, ofAccounts, Since(from), Until(to)];
        var records = await odoo.CallAsync("account.move.line", "search_read", null,
            new { domain, fields = _ledgerFields, limit = MaxLedgerLines, order = "date, move_id, id" }, cancellationToken);
        var total = (await odoo.CallAsync("account.move.line", "search_count", null, new { domain }, cancellationToken)).GetInt32();

        var d = company.Decimals;
        var running = opening;
        var lines = records.EnumerateArray().Select(l =>
        {
            running += OdooMoney.Read(l, "balance");
            return new LedgerLine(
                OdooJson.Text(l, "date") ?? string.Empty,
                OdooJson.ManyToOneName(l, "journal_id"),
                OdooJson.ManyToOneName(l, "move_id"),
                OdooJson.ManyToOneName(l, "partner_id"),
                OdooJson.Text(l, "name"),
                Money(OdooMoney.Read(l, "debit"), d),
                Money(OdooMoney.Read(l, "credit"), d),
                Money(running, d));
        }).ToList();

        var closing = opening + period.Where(p => accounts.ContainsKey(p.Key)).Sum(p => p.Value.Balance);
        var truncated = total > lines.Count;
        var message = truncated
            ? $"Showing the first {lines.Count} of {total} lines; narrow the dates to see the others. Opening and closing cover all of them."
            : null;
        return new GeneralLedger(
            [.. accounts.Values.OrderBy(a => a.Code, StringComparer.Ordinal).Select(a => $"{a.Code} {a.Name}")],
            Iso(from), Iso(to), company.Currency, Money(opening, d), Money(closing, d), lines, total, truncated, message);
    }

    private static object[] Posted => ["parent_state", "=", "posted"];

    private static object[] Since(DateOnly date) => ["date", ">=", Iso(date)];

    private static object[] Until(DateOnly date) => ["date", "<=", Iso(date)];

    private static object[] Before(DateOnly date) => ["date", "<", Iso(date)];

    private async Task<Dictionary<int, Sums>> SumsAsync(object[] domain, CancellationToken cancellationToken)
    {
        var groups = await odoo.CallAsync("account.move.line", "formatted_read_group", null,
            new { domain, groupby = _groupBy, aggregates = _aggregates }, cancellationToken);
        return groups.EnumerateArray()
            .Where(g => OdooJson.ManyToOneId(g, "account_id") is not null)
            .ToDictionary(
                g => OdooJson.ManyToOneId(g, "account_id")!.Value,
                g => new Sums(OdooMoney.Read(g, "debit:sum"), OdooMoney.Read(g, "credit:sum")));
    }

    private async Task<Dictionary<int, Account>> AccountsAsync(object[] condition, CancellationToken cancellationToken)
    {
        var records = await odoo.CallAsync("account.account", "search_read", null,
            new { domain = new object[] { condition }, fields = _accountFields }, cancellationToken);
        return records.EnumerateArray().ToDictionary(
            a => OdooJson.Number(a, "id"),
            a => new Account(OdooJson.Number(a, "id"), OdooJson.Text(a, "code") ?? string.Empty, OdooJson.Text(a, "name") ?? string.Empty,
                OdooJson.Flag(a, "include_initial_balance")));
    }

    private async Task<int?> UnaffectedEarningsAccountAsync(CancellationToken cancellationToken)
    {
        var records = await odoo.CallAsync("account.account", "search_read", null,
            new { domain = new object[] { new object[] { "account_type", "=", "equity_unaffected" } }, fields = _idField, limit = 1 }, cancellationToken);
        return records.GetArrayLength() == 1 ? OdooJson.Number(records[0], "id") : null;
    }

    /// <summary>Company currency, its decimals, and the start of the fiscal year containing <paramref name="date"/>.</summary>
    private async Task<Company> CompanyAsync(DateOnly date, CancellationToken cancellationToken)
    {
        var companies = await odoo.CallAsync("res.company", "search_read", null,
            new { domain = Array.Empty<object>(), fields = _companyFields, limit = 1 }, cancellationToken);
        var company = companies.GetArrayLength() == 1 ? companies[0] : throw new McpException("Odoo returned no company");
        var currency = OdooJson.ManyToOneName(company, "currency_id") ?? "TND";
        var currencies = await odoo.CallAsync("res.currency", "search_read", null,
            new { domain = new object[] { new object[] { "name", "=", currency } }, fields = _currencyFields, limit = 1 }, cancellationToken);
        var decimals = currencies.GetArrayLength() == 1 ? OdooJson.Number(currencies[0], "decimal_places") : 3;

        var lastMonth = int.Parse(OdooJson.Text(company, "fiscalyear_last_month") ?? "12", CultureInfo.InvariantCulture);
        var lastDay = OdooJson.Number(company, "fiscalyear_last_day") is var day and > 0 ? day : 31;
        DateOnly YearEnd(int year) => new(year, lastMonth, Math.Min(lastDay, DateTime.DaysInMonth(year, lastMonth)));
        var start = date > YearEnd(date.Year) ? YearEnd(date.Year).AddDays(1) : YearEnd(date.Year - 1).AddDays(1);
        return new Company(currency, decimals, start);
    }

    private static void RequireOrder(DateOnly from, DateOnly to)
    {
        if (from > to)
        {
            throw new McpException($"dateFrom {Iso(from)} is after dateTo {Iso(to)}");
        }
    }

    private static string Money(decimal amount, int decimals) => OdooMoney.Format(amount, decimals);

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record Account(int Id, string Code, string Name, bool CarriesHistory);

    private sealed record Company(string Currency, int Decimals, DateOnly FiscalYearStart);

    private sealed record Sums(decimal Debit, decimal Credit)
    {
        public static readonly Sums Zero = new(0m, 0m);

        public decimal Balance => Debit - Credit;
    }
}
