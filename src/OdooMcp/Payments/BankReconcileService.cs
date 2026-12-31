using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Payments;

/// <summary>
/// Reconciles bank lines through OCA <c>account_reconcile_oca</c>, only for the lines given and
/// only when <c>dryRun</c> is false. Every item is validated first (<see cref="BankReconcilePlanner"/>);
/// if one is refused, nothing is reconciled. Each line is then driven like OCA's screen does:
/// the account entries are written into the line's reconciliation data, the open items added with
/// <c>add_multiple_lines</c>, the balance checked again from Odoo's own figures, and only then
/// <c>reconcile_bank_line</c>. A note in the entry's chatter records it.
/// </summary>
public sealed class BankReconcileService(OdooClient odoo, TimeProvider clock)
{
    public const int MaxItems = 50;

    private static readonly string[] _dataFields = ["reconcile_data_info", "can_reconcile", "is_reconciled"];
    private static readonly string[] _idField = ["id"];

    public async Task<ReconcileResult> ReconcileAsync(IReadOnlyList<ReconcileItem> items, bool dryRun, CancellationToken cancellationToken)
    {
        Validate(items);
        if (!await ReconciliationService.OcaInstalledAsync(odoo, cancellationToken))
        {
            throw new McpException($"{ReconciliationService.OcaModule} is not installed on this database; Odoo 19 Community cannot reconcile bank lines without it");
        }

        var planner = new BankReconcilePlanner(odoo);
        var (currencyId, currency, transfer) = await planner.CompanyAsync(cancellationToken);
        var lines = await planner.LinesAsync(items.SelectMany(i => new[] { i.LineId, i.Target.InternalLineId ?? i.LineId }), cancellationToken);
        var planned = new List<(ReconcileItem Item, LinePlan? Plan, string? Refusal)>();
        foreach (var item in items)
        {
            var (plan, refusal) = await planner.PlanAsync(item, lines, currency, cancellationToken);
            planned.Add((item, plan, refusal));
        }

        var refused = planned.Count(p => p.Plan is null);
        if (dryRun || refused > 0)
        {
            var results = planned.SelectMany(p => Report(p.Item, p.Plan, lines, p.Refusal is null ? "ready" : "refused", p.Refusal)).ToList();
            return new ReconcileResult(true, results, refused > 0
                ? $"{refused} of {items.Count} items refused; nothing was reconciled{(dryRun ? string.Empty : " (all items must be valid)")}"
                : $"Dry run: {items.Count} items ready, nothing was reconciled. Call again with dryRun false to reconcile exactly these lines.");
        }

        var done = new List<ReconcilePlan>();
        foreach (var (item, plan, _) in planned)
        {
            done.AddRange(await ExecuteAsync(plan!, currencyId, transfer, cancellationToken));
        }

        var failed = done.Count(d => d.Status == "failed");
        return new ReconcileResult(false, done, failed == 0
            ? $"{done.Count} lines reconciled; each entry's chatter records it"
            : $"{done.Count - failed} lines reconciled, {failed} failed (left as they were: see the reasons)");
    }

    private static void Validate(IReadOnlyList<ReconcileItem> items)
    {
        if (items.Count is 0 or > MaxItems)
        {
            throw new McpException($"Give between 1 and {MaxItems} items");
        }

        var ids = items.SelectMany(i => i.Target.InternalLineId is { } other ? new[] { i.LineId, other } : [i.LineId]).ToList();
        if (ids.Count != ids.Distinct().Count())
        {
            throw new McpException("A bank line appears twice (as a line or as an internal transfer's other line)");
        }
    }

    private static IEnumerable<ReconcilePlan> Report(ReconcileItem item, LinePlan? plan, IReadOnlyDictionary<int, StatementLine> lines, string status, string? reason)
    {
        if (plan is null)
        {
            var line = lines.GetValueOrDefault(item.LineId);
            yield return new ReconcilePlan(item.LineId, line?.Journal.Name ?? string.Empty, line is null ? string.Empty : Iso(line.Date),
                line?.Label ?? string.Empty, line is null ? string.Empty : ProposalRun.Money(line.Amount, line.Journal.Currency), status, reason, []);
            yield break;
        }

        for (var step = plan; step is not null; step = step.Then)
        {
            yield return new ReconcilePlan(step.Line.Id, step.Line.Journal.Name, Iso(step.Line.Date), step.Line.Label,
                ProposalRun.Money(step.Line.Amount, step.Line.Journal.Currency), status, reason, BankReconcilePlanner.Describe(step));
        }
    }

    private async Task<List<ReconcilePlan>> ExecuteAsync(LinePlan plan, int companyCurrencyId, LedgerAccount? transfer, CancellationToken cancellationToken)
    {
        var results = new List<ReconcilePlan>();
        var first = await ExecuteLineAsync(plan, [.. plan.Counterparts.Select(c => c.Id)], companyCurrencyId, cancellationToken);
        results.Add(first);
        if (plan.Then is { } then && first.Status == "reconciled")
        {
            // The second line matches the transfer item the first one just created.
            var transferItem = await TransferItemAsync(plan.Line.MoveId, transfer!, cancellationToken);
            results.Add(transferItem is { } id
                ? await ExecuteLineAsync(then, [id], companyCurrencyId, cancellationToken)
                : Failed(then, $"the transfer item of line {plan.Line.Id} was not found; reconcile line {then.Line.Id} in the OCA screen"));
        }

        return results;
    }

    private async Task<ReconcilePlan> ExecuteLineAsync(LinePlan plan, IReadOnlyList<int> counterpartIds, int companyCurrencyId, CancellationToken cancellationToken)
    {
        var lineId = plan.Line.Id;
        var state = await StateAsync(lineId, cancellationToken);
        if (state.Reconciled)
        {
            return Failed(plan, "the line was reconciled meanwhile");
        }

        var data = BuildData(plan, state.Info, companyCurrencyId, counterpartIds.Count == 0);
        await odoo.CallAsync("account.bank.statement.line", "write", [lineId], new { vals = new { reconcile_data_info = data } }, cancellationToken);
        if (counterpartIds.Count > 0)
        {
            await odoo.CallAsync("account.bank.statement.line", "add_multiple_lines", [lineId],
                new { domain = new object[] { new object[] { "id", "in", counterpartIds.ToArray() } } }, cancellationToken);
        }

        var check = await StateAsync(lineId, cancellationToken);
        var suspense = Lines(check.Info).Where(l => Kind(l) == "suspense").Sum(l => Number(l, "amount"));
        if (!check.CanReconcile || suspense != 0)
        {
            await odoo.CallAsync("account.bank.statement.line", "clean_reconcile", [lineId], null, cancellationToken);
            return Failed(plan, $"Odoo's own figures leave {suspense.ToString(CultureInfo.InvariantCulture)} unbalanced (exchange rate or rounding); nothing was reconciled for this line");
        }

        await odoo.CallAsync("account.bank.statement.line", "reconcile_bank_line", [lineId], null, cancellationToken);
        if (!(await StateAsync(lineId, cancellationToken)).Reconciled)
        {
            return Failed(plan, "Odoo did not mark the line reconciled; check it in the OCA screen");
        }

        await odoo.NoteAsync("account.move", plan.Line.MoveId,
            $"Rapprochement bancaire via Claude (MCP), {clock.GetUtcNow():yyyy-MM-dd HH:mm} UTC : ligne {lineId} ({plan.Line.Label}, " +
            $"{ProposalRun.Money(plan.Line.Amount, plan.Line.Journal.Currency)} {plan.Line.Journal.Currency}) avec {plan.Targets}" +
            string.Concat(plan.Entries.Select(e => $" ; {e.Account} {ProposalRun.Money(e.Value ?? 0, plan.Line.Journal.Currency)}")),
            cancellationToken);
        return new ReconcilePlan(lineId, plan.Line.Journal.Name, Iso(plan.Line.Date), plan.Line.Label,
            ProposalRun.Money(plan.Line.Amount, plan.Line.Journal.Currency), "reconciled", null, BankReconcilePlanner.Describe(plan));
    }

    /// <summary>
    /// The line's reconciliation data: its liquidity items as Odoo computed them, plus the account
    /// entries, in the shape OCA's screen writes. Amounts go to the company currency at the line's
    /// own rate; without counterparts the last entry takes the exact rest so the data balances.
    /// </summary>
    private static JsonObject BuildData(LinePlan plan, JsonElement info, int companyCurrencyId, bool balanced)
    {
        var liquidity = Lines(info).Where(l => Kind(l) == "liquidity").ToList();
        var companyTotal = liquidity.Sum(l => Number(l, "amount"));
        var lineTotal = liquidity.Sum(l => Number(l, "currency_amount"));
        var rate = lineTotal == 0 ? 1 : companyTotal / lineTotal;
        var auxiliary = info.TryGetProperty("reconcile_auxiliary_id", out var aux) && aux.ValueKind == JsonValueKind.Number ? aux.GetInt32() : 1;
        var lineCurrencyId = liquidity.Select(l => (int)Number(l, "line_currency_id")).FirstOrDefault(companyCurrencyId);

        var data = new JsonArray([.. liquidity.Select(l => JsonNode.Parse(l.GetRawText()))]);
        var running = companyTotal;
        for (var i = 0; i < plan.Entries.Count; i++)
        {
            var entry = plan.Entries[i];
            var value = entry.Value ?? 0;
            var company = balanced && i == plan.Entries.Count - 1 ? -running : Math.Round(value * rate, 3, MidpointRounding.AwayFromZero);
            running += company;
            data.Add(new JsonObject
            {
                ["reference"] = $"reconcile_auxiliary;{auxiliary}",
                ["id"] = false,
                ["account_id"] = new JsonArray(entry.Account.Id, entry.Account.ToString()),
                ["partner_id"] = plan.Line.PartnerId is { } partner ? new JsonArray(partner, string.Empty) : false,
                ["date"] = Iso(plan.Line.Date),
                ["name"] = entry.Label,
                ["amount"] = company,
                ["net_amount"] = company,
                ["debit"] = company > 0 ? company : 0m,
                ["credit"] = company < 0 ? -company : 0m,
                ["kind"] = "other",
                ["currency_id"] = companyCurrencyId,
                ["line_currency_id"] = lineCurrencyId,
                ["currency_amount"] = value,
                ["analytic_distribution"] = false,
            });
            auxiliary++;
        }

        return new JsonObject
        {
            ["data"] = data,
            ["counterparts"] = new JsonArray(),
            ["reconcile_auxiliary_id"] = auxiliary,
            ["can_reconcile"] = balanced,
            ["manual_reference"] = false,
        };
    }

    private async Task<(JsonElement Info, bool CanReconcile, bool Reconciled)> StateAsync(int lineId, CancellationToken cancellationToken)
    {
        var records = await odoo.CallAsync("account.bank.statement.line", "search_read", null,
            new { domain = new object[] { new object[] { "id", "=", lineId } }, fields = _dataFields }, cancellationToken);
        if (records.GetArrayLength() != 1)
        {
            throw new OdooRequestException($"Odoo returned no bank statement line {lineId}");
        }

        var info = records[0].TryGetProperty("reconcile_data_info", out var value) && value.ValueKind == JsonValueKind.String
            ? JsonElement.Parse(value.GetString()!)
            : records[0].GetProperty("reconcile_data_info");
        return (info, OdooJson.Flag(records[0], "can_reconcile"), OdooJson.Flag(records[0], "is_reconciled"));
    }

    private async Task<int?> TransferItemAsync(int moveId, LedgerAccount transfer, CancellationToken cancellationToken)
    {
        var items = await odoo.CallAsync("account.move.line", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "move_id", "=", moveId },
                new object[] { "account_id", "=", transfer.Id },
                new object[] { "reconciled", "=", false },
            },
            fields = _idField,
            limit = 1,
        }, cancellationToken);
        return items.GetArrayLength() == 1 ? OdooJson.Number(items[0], "id") : null;
    }

    private static List<JsonElement> Lines(JsonElement info) =>
        info.ValueKind == JsonValueKind.Object && info.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array ? [.. data.EnumerateArray()] : [];

    private static string? Kind(JsonElement line) => OdooJson.Text(line, "kind");

    private static decimal Number(JsonElement line, string field) => OdooMoney.Read(line, field);

    private static ReconcilePlan Failed(LinePlan plan, string reason) =>
        new(plan.Line.Id, plan.Line.Journal.Name, Iso(plan.Line.Date), plan.Line.Label,
            ProposalRun.Money(plan.Line.Amount, plan.Line.Journal.Currency), "failed", reason, BankReconcilePlanner.Describe(plan));

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
