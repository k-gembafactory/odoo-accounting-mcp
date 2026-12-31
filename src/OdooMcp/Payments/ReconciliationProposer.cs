using System.Globalization;

namespace OdooMcp.Payments;

/// <summary>
/// Proposes what each unreconciled bank line matches. Pure: reads nothing, writes nothing. Stages,
/// in order, each working only on the lines still without a proposal:
/// <list type="number">
/// <item>Labels, by reference group: fees (split when they include VAT), VAT, interest, cash, tax debits.</item>
/// <item>Transfers between the company's own accounts with the same bank reference, FX deal or top-up labels.</item>
/// <item>Posted payments not yet matched to a bank line: one payment, then 2–3 payments of one partner.</item>
/// <item>Other transfers: opposite equal amounts, or a foreign-currency account against a local one at Odoo's rate within tolerance.</item>
/// <item>Payments with a small difference (write-off) or a date further away (low).</item>
/// <item>Card payments abroad: merchant and foreign amount against foreign-currency bills.</item>
/// <item>Open invoices and bills, only when no payment of that amount exists: exact, small difference, withholding.</item>
/// </list>
/// A payment or document is proposed for one line only.
/// </summary>
public static class ReconciliationProposer
{
    public static IReadOnlyList<Proposal> Propose(IReadOnlyList<BankLine> lines, ProposalContext context)
    {
        var run = new ProposalRun(lines, context);
        LabelClassifier.Run(run);
        TransferMatcher.RunStrong(run);
        PaymentMatcher.RunExact(run);
        PaymentMatcher.RunCombinations(run);
        TransferMatcher.RunWeak(run);
        PaymentMatcher.RunLoose(run);
        CardMatcher.Run(run);
        DocumentMatcher.Run(run);
        DocumentMatcher.RunNone(run);
        return [.. lines.Select(l => run.Results[l.Id])];
    }
}

/// <summary>The state of one proposal run: the lines, what is decided, and what is already used.</summary>
internal sealed class ProposalRun
{
    public ProposalRun(IReadOnlyList<BankLine> lines, ProposalContext context)
    {
        Lines = lines;
        Context = context;
        Config = context.Config;
    }

    public IReadOnlyList<BankLine> Lines { get; }

    public ProposalContext Context { get; }

    public ReconciliationConfig Config { get; }

    public Dictionary<int, Proposal> Results { get; } = [];

    public Dictionary<int, LineCategory> Categories { get; } = [];

    public HashSet<int> UsedPayments { get; } = [];

    public HashSet<string> UsedDocuments { get; } = [];

    public IEnumerable<BankLine> Open => Lines.Where(l => !Results.ContainsKey(l.Id));

    public BankProfile Profile => Config.Profile;

    public JournalRole Role(BankLine line) => Config.RoleOf(line.JournalCode, line.Currency, Context.CompanyCurrency);

    public LineCategory? Category(BankLine line) => Categories.TryGetValue(line.Id, out var category) ? category : null;

    public void Set(Proposal proposal) => Results[proposal.LineId] = proposal;

    public static bool SameJournal(BankLine line, string? journalCode, string journal) =>
        line.JournalCode is not null && journalCode is not null
            ? string.Equals(line.JournalCode, journalCode, StringComparison.OrdinalIgnoreCase)
            : string.Equals(line.Journal, journal, StringComparison.OrdinalIgnoreCase);

    /// <summary>Odoo's rate (company currency per unit of <paramref name="currency"/>) on a day: the latest on or before it, or null.</summary>
    public decimal? Rate(string currency, DateOnly date) =>
        Context.Rates.TryGetValue(currency, out var rates)
            ? rates.Where(r => r.Key <= date).OrderByDescending(r => r.Key).Select(r => (decimal?)r.Value).FirstOrDefault()
            : null;

    /// <summary>ISO 4217 minor units: three for the dinars and rials that use them, two otherwise.</summary>
    public static int Decimals(string currency) => currency is "TND" or "KWD" or "BHD" or "JOD" or "OMR" or "IQD" or "LYD" ? 3 : 2;

    public static string Money(decimal amount, string currency) => Odoo.OdooMoney.Format(amount, Decimals(currency));

    public static string Day(DateOnly date) => date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    public static Proposal Make(BankLine line, string kind, string confidence, string? target, IReadOnlyList<string> evidence, IReadOnlyList<string>? alternatives = null) =>
        new(line.Id, line.Journal, line.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), line.Label, line.Reference,
            Money(line.Amount, line.Currency), kind, confidence, target, evidence, alternatives ?? []);
}
