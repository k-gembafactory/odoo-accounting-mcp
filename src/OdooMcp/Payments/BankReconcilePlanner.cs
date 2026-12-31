using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Payments;

/// <summary>A journal item the reconciliation would create on the bank line's entry (amounts in the line's currency).</summary>
/// <param name="Reconciles">The open item it is matched with, if any.</param>
public sealed record PlannedJournalItem(string Account, string Debit, string Credit, string Currency, string Label, string? Reconciles);

/// <param name="Status">ready, refused (dry run or validation), reconciled or failed (execution).</param>
public sealed record ReconcilePlan(int LineId, string Journal, string Date, string Label, string Amount, string Status, string? Reason, IReadOnlyList<PlannedJournalItem> Items);

public sealed record ReconcileResult(bool DryRun, IReadOnlyList<ReconcilePlan> Lines, string Message);

/// <summary>A statement line as read for reconciliation.</summary>
internal sealed record StatementLine(int Id, BankJournal Journal, DateOnly Date, string Label, decimal Amount, bool Reconciled, int MoveId, int? PartnerId);

/// <summary>An open journal item to match: its residual in the bank line's currency (debit positive).</summary>
internal sealed record Counterpart(int Id, string Name, string Account, decimal Residual);

/// <summary>A journal item to add on an account; <paramref name="Value"/> in the line's currency, debit positive; null takes the rest.</summary>
internal sealed record AccountEntry(LedgerAccount Account, decimal? Value, string Label);

/// <summary>What one line's reconciliation does, validated: the counterparts to match and the entries to add.</summary>
internal sealed record LinePlan(StatementLine Line, IReadOnlyList<Counterpart> Counterparts, IReadOnlyList<AccountEntry> Entries, string Targets)
{
    /// <summary>For an internal transfer: the other line, matched afterwards against this line's transfer item.</summary>
    public LinePlan? Then { get; init; }
}

/// <summary>
/// Validates reconciliation items and computes the journal items they would create, reading only.
/// Refuses a line already reconciled, a payment already matched, a foreign-currency item against a
/// line in another currency, and any item whose totals do not balance.
/// </summary>
internal sealed class BankReconcilePlanner(OdooClient odoo)
{
    private static readonly string[] _lineFields = ["journal_id", "date", "payment_ref", "amount", "is_reconciled", "move_id", "partner_id"];
    private static readonly string[] _paymentFields = ["name", "state", "is_matched"];
    private static readonly string[] _closedPaymentStates = ["draft", "canceled", "rejected"];
    private static readonly string[] _openAccountTypes = ["asset_receivable", "liability_payable"];
    private static readonly string[] _itemFields = ["name", "move_name", "account_id", "amount_residual", "amount_residual_currency", "currency_id", "reconciled", "parent_state", "payment_id"];
    private static readonly string[] _balanceFields = ["balance"];
    private static readonly string[] _accountFields = ["code", "name"];
    private static readonly string[] _companyFields = ["currency_id", "transfer_account_id"];

    public async Task<(LinePlan? Plan, string? Refusal)> PlanAsync(ReconcileItem item, IReadOnlyDictionary<int, StatementLine> lines, string companyCurrency, CancellationToken cancellationToken)
    {
        var line = lines.GetValueOrDefault(item.LineId);
        if (line is null)
        {
            return (null, $"no bank statement line {item.LineId}");
        }

        if (line.Reconciled)
        {
            return (null, "the line is already reconciled");
        }

        var targets = new[] { item.Target.PaymentIds is { Count: > 0 }, item.Target.MoveLineIds is { Count: > 0 }, item.Target.Account is not null, item.Target.InternalLineId is not null };
        if (targets.Count(t => t) != 1)
        {
            return (null, "give exactly one target: paymentIds, moveLineIds, account or internalLineId");
        }

        try
        {
            return item.Target.InternalLineId is { } other
                ? await TransferAsync(item, line, lines.GetValueOrDefault(other), companyCurrency, cancellationToken)
                : (await DirectAsync(item, line, companyCurrency, cancellationToken), null);
        }
        catch (McpException refusal) when (refusal is not OdooException)
        {
            return (null, refusal.Message);
        }
    }

    public async Task<Dictionary<int, StatementLine>> LinesAsync(IEnumerable<int> ids, CancellationToken cancellationToken)
    {
        var journals = (await new BankJournals(odoo).AllAsync(cancellationToken)).ToDictionary(j => j.Id);
        var records = await odoo.CallAsync("account.bank.statement.line", "search_read", null,
            new { domain = new object[] { new object[] { "id", "in", ids.Distinct().ToArray() } }, fields = _lineFields }, cancellationToken);
        return records.EnumerateArray().Select(l => new StatementLine(
                OdooJson.Number(l, "id"),
                journals.GetValueOrDefault(OdooJson.ManyToOneId(l, "journal_id") ?? 0) ?? new BankJournal(0, OdooJson.ManyToOneName(l, "journal_id") ?? string.Empty, string.Empty, "bank", "TND", null, null),
                ReconciliationService.Date(l, "date") ?? DateOnly.MinValue,
                OdooJson.Text(l, "payment_ref") ?? string.Empty,
                OdooMoney.Read(l, "amount"),
                OdooJson.Flag(l, "is_reconciled"),
                OdooJson.ManyToOneId(l, "move_id") ?? 0,
                OdooJson.ManyToOneId(l, "partner_id")))
            .ToDictionary(l => l.Id);
    }

    public async Task<(int CurrencyId, string Currency, LedgerAccount? Transfer)> CompanyAsync(CancellationToken cancellationToken)
    {
        var companies = await odoo.CallAsync("res.company", "search_read", null,
            new { domain = Array.Empty<object>(), fields = _companyFields, limit = 1 }, cancellationToken);
        var company = companies.GetArrayLength() == 1 ? companies[0] : throw new OdooRequestException("Odoo returned no company");
        var transferId = OdooJson.ManyToOneId(company, "transfer_account_id");
        var transfer = transferId is { } id ? await AccountByIdAsync(id, cancellationToken) : null;
        return (OdooJson.ManyToOneId(company, "currency_id") ?? 0, OdooJson.ManyToOneName(company, "currency_id") ?? "TND", transfer);
    }

    public static IReadOnlyList<PlannedJournalItem> Describe(LinePlan plan)
    {
        var currency = plan.Line.Journal.Currency;
        var items = plan.Counterparts.Select(c => Item(c.Account, -c.Residual, currency, plan.Line.Label, $"{c.Name} (item {c.Id})")).ToList();
        items.AddRange(plan.Entries.Select(e => Item(e.Account.ToString(), e.Value ?? 0, currency, e.Label, null)));
        return items;
    }

    private static PlannedJournalItem Item(string account, decimal value, string currency, string label, string? reconciles) =>
        new(account, Money(value > 0 ? value : 0, currency), Money(value < 0 ? -value : 0, currency), currency, label, reconciles);

    private async Task<LinePlan> DirectAsync(ReconcileItem item, StatementLine line, string companyCurrency, CancellationToken cancellationToken)
    {
        var counterparts = item.Target.PaymentIds is { Count: > 0 } paymentIds
            ? await PaymentItemsAsync(paymentIds, line, companyCurrency, cancellationToken)
            : item.Target.MoveLineIds is { Count: > 0 } moveLineIds
                ? await MoveItemsAsync(moveLineIds, line, companyCurrency, cancellationToken)
                : [];
        var entries = new List<AccountEntry>();
        if (item.Target.Account is { } code)
        {
            entries.Add(new AccountEntry(await AccountByCodeAsync(code, cancellationToken), null, line.Label));
        }

        var targets = item.Target.Account ?? string.Join(" + ", counterparts.Select(c => c.Name));
        return Balance(new LinePlan(line, counterparts, entries, targets), item.WriteOff is null ? null : (await AccountByCodeAsync(item.WriteOff.Account, cancellationToken), item.WriteOff));
    }

    /// <summary>
    /// The line's amount plus its new items must be zero. The write-off's sign follows from the
    /// difference; with an account target, the write-off is booked like it and the account takes the rest.
    /// </summary>
    private static LinePlan Balance(LinePlan plan, (LedgerAccount Account, WriteOff Input)? writeOff)
    {
        var currency = plan.Line.Journal.Currency;
        var half = 0.5m * (decimal)Math.Pow(10, -ProposalRun.Decimals(currency));
        var remainder = -(plan.Line.Amount - plan.Counterparts.Sum(c => c.Residual));
        var entries = plan.Entries.ToList();
        var rest = entries.FirstOrDefault(e => e.Value is null);
        if (writeOff is { } w)
        {
            if (w.Input.Amount <= 0)
            {
                throw new McpException("the write-off amount must be greater than 0");
            }

            var signed = rest is not null ? -Math.Sign(plan.Line.Amount) * w.Input.Amount : remainder;
            if (rest is null && Math.Abs(Math.Abs(remainder) - w.Input.Amount) > half)
            {
                throw new McpException($"totals don't balance: the difference is {Money(remainder, currency)} {currency}, not the write-off's {Money(w.Input.Amount, currency)}");
            }

            entries.Add(new AccountEntry(w.Account, signed, w.Input.Label ?? "Écart"));
            remainder -= signed;
        }

        if (rest is not null)
        {
            if (Math.Abs(remainder) <= half)
            {
                throw new McpException("nothing is left for the account target once the write-off is booked");
            }

            entries[entries.IndexOf(rest)] = rest with { Value = remainder };
        }
        else if (Math.Abs(remainder) > half)
        {
            throw new McpException($"totals don't balance: the line is {Money(plan.Line.Amount, currency)} {currency} and its targets leave {Money(remainder, currency)}; add a writeOff of {Money(Math.Abs(remainder), currency)} or choose other targets");
        }

        return plan with { Entries = entries };
    }

    private async Task<(LinePlan?, string?)> TransferAsync(ReconcileItem item, StatementLine line, StatementLine? other, string companyCurrency, CancellationToken cancellationToken)
    {
        if (other is null || other.Reconciled || other.Journal.Id == line.Journal.Id || Math.Sign(other.Amount) == Math.Sign(line.Amount))
        {
            return (null, other is null ? $"no bank statement line {item.Target.InternalLineId}"
                : other.Reconciled ? $"line {other.Id} is already reconciled"
                : $"line {other.Id} must be on another journal, with the opposite sign");
        }

        var (_, _, transfer) = await CompanyAsync(cancellationToken);
        if (transfer is null)
        {
            return (null, "the company has no internal transfer account (Accounting settings)");
        }

        // The foreign-currency line books the transfer; the company-currency line then matches it.
        var (first, second) = other.Journal.Currency != companyCurrency && line.Journal.Currency == companyCurrency ? (other, line) : (line, other);
        if (first.Journal.Currency != companyCurrency && second.Journal.Currency != companyCurrency && first.Journal.Currency != second.Journal.Currency)
        {
            return (null, "transfers between two foreign-currency journals are not supported");
        }

        var firstPlan = new LinePlan(first, [], [new AccountEntry(transfer, -first.Amount, $"Virement interne vers {second.Journal.Name}")], $"line {second.Id}");
        // The transfer item is the opposite of the first line's bank item: its residual, in the second line's currency.
        var value = -(first.Journal.Currency == second.Journal.Currency ? first.Amount : await CompanyValueAsync(first, cancellationToken));
        var secondPlan = Balance(
            new LinePlan(second, [new Counterpart(0, $"transfer item of line {first.Id}", transfer.ToString(), value)], [], $"line {first.Id}"),
            item.WriteOff is null ? null : (await AccountByCodeAsync(item.WriteOff.Account, cancellationToken), item.WriteOff));
        return (firstPlan with { Then = secondPlan }, null);
    }

    /// <summary>A foreign-currency line's value in the company currency: its liquidity item's balance.</summary>
    private async Task<decimal> CompanyValueAsync(StatementLine line, CancellationToken cancellationToken)
    {
        var items = await odoo.CallAsync("account.move.line", "search_read", null, new
        {
            domain = new object[] { new object[] { "move_id", "=", line.MoveId }, new object[] { "account_id", "=", line.Journal.LedgerAccountId ?? 0 } },
            fields = _balanceFields,
            limit = 1,
        }, cancellationToken);
        return items.GetArrayLength() == 1 ? OdooMoney.Read(items[0], "balance") : throw new McpException($"line {line.Id} has no bank journal item");
    }

    private async Task<List<Counterpart>> PaymentItemsAsync(IReadOnlyList<int> ids, StatementLine line, string companyCurrency, CancellationToken cancellationToken)
    {
        var payments = await odoo.CallAsync("account.payment", "search_read", null,
            new { domain = new object[] { new object[] { "id", "in", ids.ToArray() } }, fields = _paymentFields }, cancellationToken);
        foreach (var id in ids)
        {
            var payment = payments.EnumerateArray().FirstOrDefault(p => OdooJson.Number(p, "id") == id);
            if (payment.ValueKind != JsonValueKind.Object)
            {
                throw new McpException($"no payment {id}");
            }

            var name = OdooJson.Text(payment, "name") ?? id.ToString(CultureInfo.InvariantCulture);
            if (_closedPaymentStates.Contains(OdooJson.Text(payment, "state")) || OdooJson.Flag(payment, "is_matched"))
            {
                throw new McpException($"payment {name} is {(OdooJson.Flag(payment, "is_matched") ? "already matched to a bank line" : OdooJson.Text(payment, "state"))}");
            }
        }

        var items = await odoo.CallAsync("account.move.line", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "payment_id", "in", ids.ToArray() },
                new object[] { "reconciled", "=", false },
                new object[] { "account_id.reconcile", "=", true },
                new object[] { "account_type", "not in", _openAccountTypes },
                new object[] { "parent_state", "=", "posted" },
            },
            fields = _itemFields,
        }, cancellationToken);
        var counterparts = items.EnumerateArray().Select(i => ToCounterpart(i, line, companyCurrency)).ToList();
        var missing = ids.Where(id => !items.EnumerateArray().Any(i => OdooJson.ManyToOneId(i, "payment_id") == id)).ToList();
        return missing.Count == 0 ? counterparts : throw new McpException($"payment(s) {string.Join(", ", missing)} have no open outstanding item");
    }

    private async Task<List<Counterpart>> MoveItemsAsync(IReadOnlyList<int> ids, StatementLine line, string companyCurrency, CancellationToken cancellationToken)
    {
        var items = await odoo.CallAsync("account.move.line", "search_read", null,
            new { domain = new object[] { new object[] { "id", "in", ids.ToArray() } }, fields = _itemFields }, cancellationToken);
        foreach (var id in ids)
        {
            var item = items.EnumerateArray().FirstOrDefault(i => OdooJson.Number(i, "id") == id);
            if (item.ValueKind != JsonValueKind.Object || OdooJson.Text(item, "parent_state") != "posted" || OdooJson.Flag(item, "reconciled") || OdooMoney.Read(item, "amount_residual") == 0)
            {
                throw new McpException($"journal item {id} is not an open posted item");
            }
        }

        return [.. items.EnumerateArray().Select(i => ToCounterpart(i, line, companyCurrency))];
    }

    private static Counterpart ToCounterpart(JsonElement item, StatementLine line, string companyCurrency)
    {
        var currency = OdooJson.ManyToOneName(item, "currency_id") ?? companyCurrency;
        var name = OdooJson.Text(item, "move_name") ?? OdooJson.Text(item, "name") ?? string.Empty;
        if (currency != line.Journal.Currency)
        {
            throw new McpException($"{name} is in {currency} but the line is in {line.Journal.Currency}: reconcile its {line.Journal.Currency} payment instead, or use the OCA screen");
        }

        var residual = currency == companyCurrency ? OdooMoney.Read(item, "amount_residual") : OdooMoney.Read(item, "amount_residual_currency");
        return new Counterpart(OdooJson.Number(item, "id"), name, OdooJson.ManyToOneName(item, "account_id") ?? string.Empty, residual);
    }

    private async Task<LedgerAccount> AccountByCodeAsync(string code, CancellationToken cancellationToken)
    {
        var accounts = await odoo.CallAsync("account.account", "search_read", null,
            new { domain = new object[] { new object[] { "code", "=", code.Trim() } }, fields = _accountFields, limit = 1 }, cancellationToken);
        return accounts.GetArrayLength() == 1
            ? new LedgerAccount(OdooJson.Number(accounts[0], "id"), OdooJson.Text(accounts[0], "code") ?? code, OdooJson.Text(accounts[0], "name") ?? string.Empty)
            : throw new McpException($"no account with code {code}");
    }

    private async Task<LedgerAccount?> AccountByIdAsync(int id, CancellationToken cancellationToken)
    {
        var accounts = await odoo.CallAsync("account.account", "search_read", null,
            new { domain = new object[] { new object[] { "id", "=", id } }, fields = _accountFields, limit = 1 }, cancellationToken);
        return accounts.GetArrayLength() == 1
            ? new LedgerAccount(id, OdooJson.Text(accounts[0], "code") ?? string.Empty, OdooJson.Text(accounts[0], "name") ?? string.Empty)
            : null;
    }

    private static string Money(decimal amount, string currency) => ProposalRun.Money(amount, currency);
}
