using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Odoo;

namespace OdooMcp.Payments;

/// <param name="Journal">Only lines of this journal are returned; counterparts are still searched on every journal.</param>
/// <param name="Kinds">Only these kinds (payment, document, internal_transfer, …).</param>
/// <param name="MinConfidence">high, medium, low or none (everything).</param>
public sealed record ProposalQuery(
    string? Journal = null,
    DateOnly? DateFrom = null,
    DateOnly? DateTo = null,
    IReadOnlyList<string>? Kinds = null,
    string? MinConfidence = null,
    int Limit = ProposalQuery.DefaultLimit,
    int Offset = 0,
    bool Compact = false)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 500;
}

/// <param name="Total">Proposals matching the filters, before paging.</param>
/// <param name="Proposals">The page, unless compact output was asked for.</param>
/// <param name="Lines">The page as one line each (compact output): id | date | journal | amount | label | kind | confidence | target.</param>
/// <param name="Summary">Count by kind, over every proposal matching the filters.</param>
/// <param name="ByConfidence">Count by confidence, over every proposal matching the filters.</param>
public sealed record ReconciliationProposals(
    int Total,
    int Offset,
    IReadOnlyList<Proposal>? Proposals,
    IReadOnlyList<string>? Lines,
    IReadOnlyDictionary<string, int> Summary,
    IReadOnlyDictionary<string, int> ByConfidence,
    string Message);

/// <summary>
/// Reads every unreconciled bank line, the posted payments not yet matched to a bank line, open
/// documents, foreign-currency bills, Odoo's rates and the configured accounts, then proposes matches
/// with <see cref="ReconciliationProposer"/>. Read-only.
/// </summary>
public sealed class ReconciliationService(OdooClient odoo, ReconciliationConfig config)
{
    public const int MaxLines = 2000;
    public const string OcaModule = "account_reconcile_oca";

    private static readonly string[] _confidences = ["high", "medium", "low", "none"];
    private static readonly string[] _kinds = ["payment", "document", "internal_transfer", "bank_fee", "fee_vat", "interest", "cash_withdrawal", "tax_payment", "missing_document", "none"];
    private static readonly string[] _lineFields = ["journal_id", "date", "payment_ref", "ref", "amount", "partner_id", "narration"];
    private static readonly string[] _moveFields = ["name", "move_type", "commercial_partner_id", "currency_id", "amount_residual", "amount_total", "invoice_date"];
    private static readonly string[] _moveTypes = ["out_invoice", "out_refund", "in_invoice", "in_refund"];
    private static readonly string[] _billTypes = ["in_invoice", "in_refund"];
    private static readonly string[] _openStates = ["not_paid", "partial"];
    private static readonly string[] _closedPaymentStates = ["draft", "canceled", "rejected"];
    private static readonly string[] _paymentFields = ["name", "payment_type", "partner_id", "amount", "currency_id", "date", "memo", "journal_id", "reconciled_invoice_ids", "reconciled_bill_ids"];
    private static readonly string[] _openAccountTypes = ["asset_receivable", "liability_payable"];
    private static readonly string[] _billFields = ["name", "ref", "commercial_partner_id", "currency_id", "amount_total", "invoice_date", "payment_state"];
    private static readonly string[] _nameRefFields = ["name", "ref"];
    private static readonly string[] _moveIdField = ["move_id"];
    private static readonly string[] _rateFields = ["name", "inverse_company_rate", "rate"];
    private static readonly string[] _moduleFields = ["name", "state"];
    private static readonly string[] _companyFields = ["currency_id", "income_currency_exchange_account_id", "expense_currency_exchange_account_id"];

    public async Task<ReconciliationProposals> ProposeAsync(ProposalQuery query, CancellationToken cancellationToken)
    {
        Validate(query);
        var journals = new BankJournals(odoo);
        var all = await journals.AllAsync(cancellationToken);
        var only = query.Journal is null ? null : await journals.FindAsync(query.Journal, cancellationToken);
        var lines = await LinesAsync(all, cancellationToken);
        var ocaInstalled = await OcaInstalledAsync(odoo, cancellationToken);
        if (lines.Count == 0)
        {
            return new ReconciliationProposals(0, 0, [], null, new Dictionary<string, int>(), new Dictionary<string, int>(), "No unreconciled bank lines");
        }

        var context = await ContextAsync(all, lines, cancellationToken);
        var proposals = ReconciliationProposer.Propose(lines, context)
            .Where(p => only is null || p.Journal == only.Name)
            .Where(p => query.DateFrom is null || string.CompareOrdinal(p.Date, Iso(query.DateFrom.Value)) >= 0)
            .Where(p => query.DateTo is null || string.CompareOrdinal(p.Date, Iso(query.DateTo.Value)) <= 0)
            .Where(p => query.Kinds is not { Count: > 0 } || query.Kinds.Contains(p.Kind, StringComparer.OrdinalIgnoreCase))
            .Where(p => Array.IndexOf(_confidences, p.Confidence) <= Array.IndexOf(_confidences, query.MinConfidence?.ToLowerInvariant() ?? "none"))
            .ToList();
        var page = proposals.Skip(query.Offset).Take(query.Limit).ToList();
        return new ReconciliationProposals(
            proposals.Count,
            query.Offset,
            query.Compact ? null : page,
            query.Compact ? [.. page.Select(CompactLine)] : null,
            proposals.GroupBy(p => p.Kind).ToDictionary(g => g.Key, g => g.Count()),
            proposals.GroupBy(p => p.Confidence).ToDictionary(g => g.Key, g => g.Count()),
            Message(lines.Count, proposals.Count, page.Count, query.Offset, ocaInstalled));
    }

    /// <summary>Whether OCA's bank reconciliation (the screen, and what odoo_reconcile_bank_lines drives) is installed.</summary>
    public static async Task<bool> OcaInstalledAsync(OdooClient odoo, CancellationToken cancellationToken)
    {
        var modules = await odoo.CallAsync("ir.module.module", "search_read", null, new
        {
            domain = new object[] { new object[] { "name", "=", OcaModule }, new object[] { "state", "=", "installed" } },
            fields = _moduleFields,
            limit = 1,
        }, cancellationToken);
        return modules.GetArrayLength() == 1;
    }

    private static void Validate(ProposalQuery query)
    {
        if (query.Limit is < 1 or > ProposalQuery.MaxLimit)
        {
            throw new McpException($"limit must be between 1 and {ProposalQuery.MaxLimit}");
        }

        if (query.Offset < 0)
        {
            throw new McpException("offset cannot be negative");
        }

        if (query.MinConfidence is { } min && !_confidences.Contains(min.ToLowerInvariant()))
        {
            throw new McpException($"minConfidence must be one of {string.Join(", ", _confidences)}");
        }

        if (query.Kinds?.FirstOrDefault(k => !_kinds.Contains(k.ToLowerInvariant())) is { } unknown)
        {
            throw new McpException($"Unknown kind '{unknown}' (known: {string.Join(", ", _kinds)})");
        }
    }

    private static string Message(int unreconciled, int total, int shown, int offset, bool ocaInstalled)
    {
        var cut = unreconciled == MaxLines ? $" (the first {MaxLines}: reconcile some, then ask again)" : string.Empty;
        var head = $"{unreconciled} unreconciled lines across every bank journal{cut}; {total} match the filters, {shown} shown from {offset}. Nothing was reconciled. ";
        return head + (ocaInstalled
            ? "Apply a proposal by passing its 'apply' item to odoo_reconcile_bank_lines (dry run first), or validate it in OCA's reconciliation screen (open the bank journal → Reconcile)."
            : $"Odoo 19 Community has no bank reconciliation screen and {OcaModule} is not installed on this database: install it (docker/odoo/README.md) to validate these matches; odoo_reconcile_bank_lines needs it too.");
    }

    private static string CompactLine(Proposal p)
    {
        var label = p.Label.Length > 60 ? p.Label[..60] : p.Label;
        return $"{p.LineId} | {p.Date} | {p.Journal} | {p.Amount} | {label} | {p.Kind} | {p.Confidence} | {p.Target ?? "-"}";
    }

    private async Task<List<BankLine>> LinesAsync(IReadOnlyList<BankJournal> journals, CancellationToken cancellationToken)
    {
        var banks = journals.Where(j => j.Type == "bank").ToDictionary(j => j.Id);
        var records = await odoo.CallAsync("account.bank.statement.line", "search_read", null, new
        {
            domain = new object[] { new object[] { "is_reconciled", "=", false }, new object[] { "journal_id", "in", banks.Keys.ToArray() } },
            fields = _lineFields,
            limit = MaxLines,
            order = "date, id",
        }, cancellationToken);
        return [.. records.EnumerateArray().Select(l =>
        {
            var bank = banks.GetValueOrDefault(OdooJson.ManyToOneId(l, "journal_id") ?? 0);
            return new BankLine(
                OdooJson.Number(l, "id"),
                bank?.Name ?? OdooJson.ManyToOneName(l, "journal_id") ?? string.Empty,
                bank?.Currency ?? "TND",
                Date(l, "date") ?? DateOnly.MinValue,
                OdooJson.Text(l, "payment_ref") ?? string.Empty,
                OdooJson.Text(l, "ref"),
                OdooMoney.Read(l, "amount"),
                bank?.Code,
                OdooJson.ManyToOneId(l, "partner_id"),
                OdooJson.ManyToOneName(l, "partner_id"),
                OdooJson.Text(l, "narration"));
        })];
    }

    private async Task<ProposalContext> ContextAsync(IReadOnlyList<BankJournal> journals, List<BankLine> lines, CancellationToken cancellationToken)
    {
        var accounts = new AccountResolver(odoo);
        var first = lines.Min(l => l.Date);
        var last = lines.Max(l => l.Date);
        var company = await odoo.CallAsync("res.company", "search_read", null,
            new { domain = Array.Empty<object>(), fields = _companyFields, limit = 1 }, cancellationToken);
        var settings = company.GetArrayLength() == 1 ? company[0] : default;
        var companyCurrency = settings.ValueKind == JsonValueKind.Object ? OdooJson.ManyToOneName(settings, "currency_id") ?? string.Empty : string.Empty;
        var foreign = journals.Where(j => j.Type == "bank" && j.Currency != companyCurrency).Select(j => j.Currency).Distinct().ToList();
        return new ProposalContext(
            await accounts.FindAsync(config.BankFeeAccount, cancellationToken),
            await accounts.FindAsync(config.FeeVatAccount, cancellationToken),
            journals.FirstOrDefault(j => j.Type == "cash")?.Name,
            await OpenDocumentsAsync(cancellationToken))
        {
            Payments = await PaymentsAsync(journals, cancellationToken),
            ForeignBills = await ForeignBillsAsync(companyCurrency, first.AddDays(-config.PaymentMaxDays), cancellationToken),
            CompanyCurrency = companyCurrency,
            Rates = await RatesAsync(foreign, first.AddDays(-10), last, cancellationToken),
            Accounts = new ProposalAccounts(
                Interest: await accounts.FindAsync(config.InterestAccount, cancellationToken),
                Cash: await accounts.FindAsync(config.CashAccount, cancellationToken),
                TaxPayment: await accounts.FindAsync(config.TaxPaymentAccount, cancellationToken),
                CustomerWithholding: await accounts.FindAsync(config.CustomerWithholdingAccount, cancellationToken),
                SupplierWithholding: await accounts.FindAsync(config.SupplierWithholdingAccount, cancellationToken),
                WriteOff: await accounts.FindAsync(config.WriteOffAccount, cancellationToken),
                FxLoss: await accounts.ByIdAsync(Many2One(settings, "expense_currency_exchange_account_id"), cancellationToken),
                FxGain: await accounts.ByIdAsync(Many2One(settings, "income_currency_exchange_account_id"), cancellationToken)),
            Config = config,
        };
    }

    private async Task<List<OpenItem>> OpenDocumentsAsync(CancellationToken cancellationToken)
    {
        var moves = await odoo.CallAsync("account.move", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "move_type", "in", _moveTypes },
                new object[] { "state", "=", "posted" },
                new object[] { "payment_state", "in", _openStates },
            },
            fields = _moveFields,
        }, cancellationToken);
        var ids = moves.EnumerateArray().Select(m => OdooJson.Number(m, "id")).ToArray();
        var lines = await OpenMoveLinesAsync(ids, cancellationToken);
        return [.. moves.EnumerateArray().Select(m => new OpenItem(
            OdooJson.Text(m, "name") ?? string.Empty,
            OdooJson.Text(m, "move_type") switch
            {
                "out_invoice" => "invoice",
                "out_refund" => "credit_note",
                "in_invoice" => "bill",
                _ => "refund",
            },
            OdooJson.ManyToOneName(m, "commercial_partner_id"),
            OdooJson.ManyToOneName(m, "currency_id") ?? "TND",
            OdooMoney.Read(m, "amount_residual"),
            Date(m, "invoice_date"),
            OdooJson.Number(m, "id"),
            OdooJson.ManyToOneId(m, "commercial_partner_id"),
            OdooMoney.Read(m, "amount_total"),
            lines.GetValueOrDefault(OdooJson.Number(m, "id")) ?? []))];
    }

    /// <summary>Each open document's unreconciled receivable or payable items, by document id.</summary>
    private async Task<Dictionary<int, List<int>>> OpenMoveLinesAsync(int[] moveIds, CancellationToken cancellationToken)
    {
        if (moveIds.Length == 0)
        {
            return [];
        }

        var lines = await odoo.CallAsync("account.move.line", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "move_id", "in", moveIds },
                new object[] { "account_type", "in", _openAccountTypes },
                new object[] { "reconciled", "=", false },
            },
            fields = _moveIdField,
        }, cancellationToken);
        return lines.EnumerateArray().GroupBy(l => OdooJson.ManyToOneId(l, "move_id") ?? 0)
            .ToDictionary(g => g.Key, g => g.Select(l => OdooJson.Number(l, "id")).ToList());
    }

    /// <summary>Posted payments not yet matched to a bank line (Odoo 17+: is_matched false), with the documents they paid.</summary>
    private async Task<List<PaymentCandidate>> PaymentsAsync(IReadOnlyList<BankJournal> journals, CancellationToken cancellationToken)
    {
        var payments = await odoo.CallAsync("account.payment", "search_read", null, new
        {
            domain = new object[] { new object[] { "state", "not in", _closedPaymentStates }, new object[] { "is_matched", "=", false } },
            fields = _paymentFields,
        }, cancellationToken);
        var documentIds = payments.EnumerateArray()
            .SelectMany(p => Ids(p, "reconciled_invoice_ids").Concat(Ids(p, "reconciled_bill_ids"))).Distinct().ToArray();
        var documents = await DocumentNamesAsync(documentIds, cancellationToken);
        var byId = journals.ToDictionary(j => j.Id);
        return [.. payments.EnumerateArray().Select(p =>
        {
            var journal = byId.GetValueOrDefault(OdooJson.ManyToOneId(p, "journal_id") ?? 0);
            return new PaymentCandidate(
                OdooJson.Number(p, "id"),
                OdooJson.Text(p, "name") ?? string.Empty,
                OdooJson.Text(p, "payment_type") ?? string.Empty,
                OdooJson.ManyToOneId(p, "partner_id"),
                OdooJson.ManyToOneName(p, "partner_id"),
                journal?.Code,
                journal?.Name ?? OdooJson.ManyToOneName(p, "journal_id") ?? string.Empty,
                OdooJson.ManyToOneName(p, "currency_id") ?? "TND",
                OdooMoney.Read(p, "amount"),
                Date(p, "date") ?? DateOnly.MinValue,
                OdooJson.Text(p, "memo"),
                [.. Ids(p, "reconciled_invoice_ids").Concat(Ids(p, "reconciled_bill_ids")).SelectMany(id => documents.GetValueOrDefault(id) ?? [])]);
        })];
    }

    /// <summary>Each document's number and supplier reference, by id.</summary>
    private async Task<Dictionary<int, List<string>>> DocumentNamesAsync(int[] ids, CancellationToken cancellationToken)
    {
        if (ids.Length == 0)
        {
            return [];
        }

        var moves = await odoo.CallAsync("account.move", "search_read", null,
            new { domain = new object[] { new object[] { "id", "in", ids } }, fields = _nameRefFields }, cancellationToken);
        return moves.EnumerateArray().ToDictionary(
            m => OdooJson.Number(m, "id"),
            m => new[] { OdooJson.Text(m, "name"), OdooJson.Text(m, "ref") }.OfType<string>().ToList());
    }

    private async Task<List<ForeignBill>> ForeignBillsAsync(string companyCurrency, DateOnly from, CancellationToken cancellationToken)
    {
        var bills = await odoo.CallAsync("account.move", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "move_type", "in", _billTypes },
                new object[] { "state", "=", "posted" },
                new object[] { "currency_id.name", "!=", companyCurrency },
                new object[] { "invoice_date", ">=", Iso(from) },
            },
            fields = _billFields,
        }, cancellationToken);
        return [.. bills.EnumerateArray().Select(b => new ForeignBill(
            OdooJson.Number(b, "id"),
            OdooJson.Text(b, "name") ?? string.Empty,
            OdooJson.Text(b, "ref"),
            OdooJson.ManyToOneId(b, "commercial_partner_id"),
            OdooJson.ManyToOneName(b, "commercial_partner_id"),
            OdooJson.ManyToOneName(b, "currency_id") ?? string.Empty,
            OdooMoney.Read(b, "amount_total"),
            Date(b, "invoice_date"),
            OdooJson.Text(b, "payment_state") is "not_paid" or "partial"))];
    }

    private static int? Many2One(JsonElement record, string field) =>
        record.ValueKind == JsonValueKind.Object ? OdooJson.ManyToOneId(record, field) : null;

    /// <summary>Company currency per unit of each foreign currency, by day, from Odoo's rates.</summary>
    private async Task<Dictionary<string, IReadOnlyDictionary<DateOnly, decimal>>> RatesAsync(List<string> currencies, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<DateOnly, decimal>>();
        foreach (var currency in currencies)
        {
            result[currency] = await RatesAsync(currency, from, to, cancellationToken);
        }

        return result;
    }

    private async Task<Dictionary<DateOnly, decimal>> RatesAsync(string currency, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var rates = await odoo.CallAsync("res.currency.rate", "search_read", null, new
        {
            domain = new object[]
            {
                new object[] { "currency_id.name", "=", currency },
                new object[] { "name", ">=", Iso(from) },
                new object[] { "name", "<=", Iso(to) },
            },
            fields = _rateFields,
        }, cancellationToken);
        var result = new Dictionary<DateOnly, decimal>();
        foreach (var rate in rates.EnumerateArray())
        {
            var inverse = OdooMoney.Read(rate, "inverse_company_rate");
            var direct = OdooMoney.Read(rate, "rate");
            var value = inverse > 0 ? inverse : direct > 0 ? 1 / direct : 0;
            if (Date(rate, "name") is { } day && value > 0)
            {
                result[day] = value;
            }
        }

        return result;
    }

    private static IEnumerable<int> Ids(JsonElement record, string field) =>
        record.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetInt32())
            : [];

    internal static DateOnly? Date(JsonElement record, string field) =>
        OdooJson.Text(record, field) is { } text && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>Finds an account by code, trying each configured pattern in order.</summary>
public sealed class AccountResolver(OdooClient odoo)
{
    private static readonly string[] _fields = ["code", "name"];

    public async Task<LedgerAccount?> ByIdAsync(int? id, CancellationToken cancellationToken)
    {
        if (id is null)
        {
            return null;
        }

        var accounts = await odoo.CallAsync("account.account", "search_read", null,
            new { domain = new object[] { new object[] { "id", "=", id.Value } }, fields = _fields, limit = 1 }, cancellationToken);
        return accounts.GetArrayLength() == 1
            ? new LedgerAccount(id.Value, OdooJson.Text(accounts[0], "code") ?? string.Empty, OdooJson.Text(accounts[0], "name") ?? string.Empty)
            : null;
    }

    /// <summary>The first account found, or null (also when no pattern is configured).</summary>
    public async Task<LedgerAccount?> FindAsync(IReadOnlyList<string> codePatterns, CancellationToken cancellationToken)
    {
        foreach (var pattern in codePatterns)
        {
            var accounts = await odoo.CallAsync("account.account", "search_read", null,
                new { domain = new object[] { new object[] { "code", "=like", pattern } }, fields = _fields, order = "code", limit = 1 }, cancellationToken);
            if (accounts.GetArrayLength() == 1)
            {
                return new LedgerAccount(OdooJson.Number(accounts[0], "id"), OdooJson.Text(accounts[0], "code") ?? string.Empty, OdooJson.Text(accounts[0], "name") ?? string.Empty);
            }
        }

        return null;
    }
}
