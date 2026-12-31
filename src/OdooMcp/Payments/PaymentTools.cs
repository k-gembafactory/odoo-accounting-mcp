using System.ComponentModel;
using ModelContextProtocol.Server;

namespace OdooMcp.Payments;

[McpServerToolType]
public sealed class PaymentTools(
    DraftPaymentService payments,
    StatementImportService statements,
    ReconciliationService reconciliation,
    BankLinePartnerService bankLines,
    BankQueryService queries,
    BankReconcileService reconcile)
{
    [McpServerTool(Name = "odoo_set_bank_line_partner", Title = "Set bank line partner", ReadOnly = false, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Sets the partner of an unreconciled bank statement line (ids from odoo_search_bank_lines or odoo_propose_reconciliations), " +
        "so proposals and Odoo's reconciliation screen consider that partner's items. Changes nothing else; reconciled lines are refused.")]
    public Task<BankLinePartnerResult> SetBankLinePartnerAsync(
        [Description("The bank statement line's id.")] int lineId,
        [Description("The Odoo partner id (from odoo_search_partners).")] int partnerId,
        CancellationToken cancellationToken = default) =>
        bankLines.SetPartnerAsync(lineId, partnerId, cancellationToken);

    [McpServerTool(Name = "odoo_propose_reconciliations", Title = "Propose bank reconciliations", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Proposes what each unreconciled bank line matches; reads only. Counterparts are always searched on every bank journal, " +
        "whatever the filter. In order: the configured bank profile's label rules, by reference group (bank fees; commissions including VAT, " +
        "split into fee + deductible VAT; VAT alone; overdraft interest; cash withdrawals; a foreign-currency withdrawal's commission and VAT; " +
        "tax direct debits as tax_payment, never a bill); transfers between the company's accounts (same bank operation, FX deal or card " +
        "top-up: high; equal opposite amounts within 3 days, or a foreign-currency account against a local one within 1 day at Odoo's rate " +
        "±3 %: medium); posted payments not yet matched to a bank line (same journal + bank reference in the memo: high; same journal within " +
        "10 days: high if unique; another journal: medium, flag wrong_journal; further dates: low, flag date_mismatch; 2–3 payments of one " +
        "partner summing exactly; a difference up to 1 as write-off); card payments abroad by merchant alias and foreign amount (FX " +
        "difference), else kind missing_document with the merchant, currency, amount and date read from the label; and, only when no " +
        "payment of the amount exists, open invoices and bills (exact, a difference up to 1 as write-off, or 0.5–3 % short = " +
        "probable_withholding, medium at most). Windows and tolerances are the defaults unless configured. Accounts come from the " +
        "company's reconciliation configuration and Odoo's settings; a proposal says when one is not configured. Each proposal has " +
        "evidence, flags, any difference, and an 'apply' item to pass to odoo_reconcile_bank_lines.")]
    public Task<ReconciliationProposals> ProposeReconciliationsAsync(
        [Description("Return only lines of this bank journal (name, code, IBAN or account number); omit for all.")] string? journal = null,
        [Description("Only lines dated from, YYYY-MM-DD.")] DateOnly? dateFrom = null,
        [Description("Only lines dated to, YYYY-MM-DD.")] DateOnly? dateTo = null,
        [Description("Only these kinds: payment, document, internal_transfer, bank_fee, fee_vat, interest, cash_withdrawal, tax_payment, missing_document, none.")] string[]? kind = null,
        [Description("Only proposals at least this confident: high, medium, low or none (all, the default).")] string? minConfidence = null,
        [Description("Page size, 1–500; default 50.")] int limit = ProposalQuery.DefaultLimit,
        [Description("Proposals to skip, for paging.")] int offset = 0,
        [Description("One line per proposal (id | date | journal | amount | label | kind | confidence | target) instead of full detail.")] bool compact = false,
        CancellationToken cancellationToken = default) =>
        reconciliation.ProposeAsync(new ProposalQuery(journal, dateFrom, dateTo, kind, minConfidence, limit, offset, compact), cancellationToken);

    [McpServerTool(Name = "odoo_reconcile_bank_lines", Title = "Reconcile bank lines", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Reconciles the bank lines given, through OCA account_reconcile_oca. DRY RUN BY DEFAULT: with dryRun true (the default) " +
        "it only validates and returns the exact journal items each line would get. It reconciles only with dryRun false, only the lines " +
        "listed, and only if every item is valid: a line already reconciled, a payment already matched to a bank line, an item in another " +
        "currency than the line, or totals that don't balance refuse the whole call. Targets: paymentIds (posted payments not yet matched), " +
        "moveLineIds (open receivable/payable items), account (a code taking the line's amount, e.g. the bank fees account), or internalLineId " +
        "(another of the company's bank lines: both are reconciled through the company's internal transfer account). writeOff books a " +
        "difference (e.g. a commission's VAT, a stamp duty or rounding, an FX difference). Each reconciliation is noted in the entry's chatter. Use the 'apply' items from " +
        "odoo_propose_reconciliations, show the dry run to the user, and run it for real only once they confirm.")]
    public Task<ReconcileResult> ReconcileBankLinesAsync(
        [Description("The lines to reconcile, at most 50.")] ReconcileItem[] items,
        [Description("true (default): validate and show the journal items, change nothing. false: reconcile.")] bool dryRun = true,
        CancellationToken cancellationToken = default) =>
        reconcile.ReconcileAsync(items, dryRun, cancellationToken);

    [McpServerTool(Name = "odoo_search_bank_lines", Title = "Search bank lines", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Finds bank statement lines with their ids, newest first, at most 200 with the total count: by journal, dates, text in the " +
        "label or reference, amount (either sign) and whether they are reconciled.")]
    public Task<BankLineSearchResult> SearchBankLinesAsync(
        [Description("Bank journal: name, code, IBAN or account number; omit for all.")] string? journal = null,
        [Description("Date from, YYYY-MM-DD.")] DateOnly? dateFrom = null,
        [Description("Date to, YYYY-MM-DD.")] DateOnly? dateTo = null,
        [Description("Text found in the label or the bank reference, case-insensitive.")] string? text = null,
        [Description("Amount, matched as credit or debit, e.g. 120.500.")] decimal? amount = null,
        [Description("true: reconciled only; false: unreconciled only; omit for both.")] bool? reconciled = null,
        CancellationToken cancellationToken = default) =>
        queries.SearchLinesAsync(new BankLineSearch(journal, dateFrom, dateTo, text, amount, reconciled), cancellationToken);

    [McpServerTool(Name = "odoo_search_payments", Title = "Search payments", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Finds posted payments, newest first, at most 200 with the total count: memo, journal, date, direction, amount, whether " +
        "they are already matched to a bank line (matched) and the invoices or bills they paid.")]
    public Task<PaymentSearchResult> SearchPaymentsAsync(
        [Description("Odoo partner id (from odoo_search_partners).")] int? partnerId = null,
        [Description("Bank or cash journal: name, code, IBAN or account number.")] string? journal = null,
        [Description("Exact amount in the payment's currency.")] decimal? amount = null,
        [Description("Date from, YYYY-MM-DD.")] DateOnly? dateFrom = null,
        [Description("Date to, YYYY-MM-DD.")] DateOnly? dateTo = null,
        [Description("true: matched to a bank line; false: still waiting for one; omit for both.")] bool? matched = null,
        CancellationToken cancellationToken = default) =>
        queries.SearchPaymentsAsync(new PaymentSearch(partnerId, journal, amount, dateFrom, dateTo, matched), cancellationToken);

    [McpServerTool(Name = "odoo_bank_statement_status", Title = "Bank statement status", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Per bank journal: its statements in order (name, first and last line date, opening, closing, line count), gaps (a " +
        "statement not opening at the previous closing balance, or months without a statement), the last line's date and the number of " +
        "unreconciled lines.")]
    public Task<StatementStatusResult> BankStatementStatusAsync(CancellationToken cancellationToken = default) =>
        queries.StatementStatusAsync(cancellationToken);

    [McpServerTool(Name = "odoo_import_bank_statement", Title = "Import bank statement", ReadOnly = false, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Imports a bank statement into the Odoo journal whose bank account is its IBAN, RIB or card number. Read the bank's file yourself " +
        "(a monthly statement usually has Date, Libellé, Référence, Date de valeur, Débit, Crédit, an opening 'Solde au' and a " +
        "closing 'Solde'; a card extract has no balances) and pass every line with signed amounts (credit +, debit -). With both " +
        "balances, opening + lines must equal closing or nothing is imported: fix the misread line and retry. Lines already " +
        "imported (same date, amount, reference and label, counted, so two identical lines in one statement are both kept) are " +
        "skipped, so re-importing is safe. The result says whether the statement opens at the previous one's closing balance. " +
        "A line's partnerHint (e.g. the merchant from the card extract) and narration are stored without changing its label. Nothing is reconciled.")]
    public Task<StatementImportResult> ImportBankStatementAsync(
        [Description("The statement's IBAN, national account number (RIB, matched against the end of the journal's IBAN) or card number; a journal name or code also works.")] string account,
        [Description("Every line of the statement, in order.")] StatementLineInput[] lines,
        [Description("Opening balance ('Solde au' the day before the period). Omit for a card extract.")] decimal? openingBalance = null,
        [Description("Closing balance ('Solde' at the bottom). Omit for a card extract.")] decimal? closingBalance = null,
        [Description("Statement name; defaults to the journal and the period.")] string? name = null,
        CancellationToken cancellationToken = default) =>
        statements.ImportAsync(new StatementImport(account, lines, openingBalance, closingBalance, name), cancellationToken);

    [McpServerTool(Name = "odoo_create_draft_payment", Title = "Draft payment", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Prepares a DRAFT payment against a posted customer invoice, supplier bill or refund: money received for an " +
        "invoice, money paid for a bill. Never posted. The amount may be partial but not more than what is due; the journal " +
        "must be a bank or cash journal in the document's currency. Confirming it in Odoo posts it; it then still has to be " +
        "matched on the document or through bank reconciliation. When the money already appears on an imported bank statement, " +
        "prefer reconciling that line instead of creating a payment.")]
    public Task<DraftPaymentResult> CreateDraftPaymentAsync(
        [Description("The invoice, bill or refund number (e.g. INV-2026-00012) or id.")] string document,
        [Description("Amount in the document's currency, greater than 0, at most the amount due.")] decimal amount,
        [Description("Bank or cash journal: its name (e.g. Bank TND), code, IBAN or card number.")] string journal,
        [Description("Payment date, YYYY-MM-DD. Defaults to today.")] DateOnly? date = null,
        [Description("Memo; defaults to the document's number.")] string? memo = null,
        CancellationToken cancellationToken = default) =>
        payments.CreateAsync(new DraftPaymentRequest(document, amount, journal, date, memo), cancellationToken);
}
