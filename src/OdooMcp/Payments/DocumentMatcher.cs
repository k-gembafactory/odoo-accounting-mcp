namespace OdooMcp.Payments;

/// <summary>
/// The fallback: open invoices, bills and refunds, only for lines no payment can cover (a
/// payment always wins: proposing the bill as well would pay it twice). Exact amount first, then
/// one item within the write-off tolerance, then a probable withholding (0.5–3 % short).
/// </summary>
internal static class DocumentMatcher
{
    private static readonly string[] _legalForms = ["SARL", "SUARL", "GMBH", "SAS", "SASU", "SOCIETE", "STE", "LTD", "INC", "EURL"];

    /// <summary>Lines a document may settle: unlabelled ones and supplier refunds.</summary>
    private static bool MayBeDocument(ProposalRun run, BankLine line) => run.Category(line) is null or LineCategory.SupplierRefund;

    public static void Run(ProposalRun run)
    {
        foreach (var line in run.Open.Where(l => MayBeDocument(run, l)).ToList())
        {
            if (CoveringPayment(run, line) is { } payment)
            {
                run.Set(ProposalRun.Make(line, "none", "none", null,
                    [$"payment {payment.Name} of the same amount ({ProposalRun.Day(payment.Date)}) is proposed for another line: no open document is proposed, to avoid paying twice"],
                    [payment.Name]));
                continue;
            }

            var proposal = Exact(run, line) ?? WithWriteOff(run, line) ?? Withholding(run, line);
            if (proposal is not null)
            {
                run.Set(proposal);
            }
        }
    }

    /// <summary>Everything left: none, with at most three alternatives of the same partner or close in amount.</summary>
    public static void RunNone(ProposalRun run)
    {
        foreach (var line in run.Open.ToList())
        {
            var why = run.Category(line) switch
            {
                LineCategory.TransferOut or LineCategory.TransferIn or LineCategory.FxDeal => "a transfer between the company's accounts, but no counterpart line was found on the other account",
                LineCategory.SupplierRefund => "a supplier refund, but no open supplier refund of this amount",
                _ => "no payment, transfer or open item of this amount, currency and direction",
            };
            run.Set(ProposalRun.Make(line, "none", "none", null, [why], [.. Alternatives(run, line, null).Select(Describe)]));
        }
    }

    private static PaymentCandidate? CoveringPayment(ProposalRun run, BankLine line) =>
        run.Context.Payments.FirstOrDefault(p => PaymentMatcher.Fits(line, p) && p.Amount == Math.Abs(line.Amount)
            && Math.Abs(p.Date.DayNumber - line.Date.DayNumber) <= run.Config.PaymentWindowDays);

    private static IEnumerable<OpenItem> Fitting(ProposalRun run, BankLine line) =>
        run.Context.OpenItems.Where(i => i.Currency == line.Currency && !run.UsedDocuments.Contains(i.Number) && FitsDirection(run, line, i));

    /// <summary>Money in settles invoices and supplier refunds; money out bills and credit notes. A REMBOURSEMENT/DEPENSE line only supplier refunds.</summary>
    private static bool FitsDirection(ProposalRun run, BankLine line, OpenItem item) =>
        run.Category(line) == LineCategory.SupplierRefund ? item.Kind == "refund"
        : line.Amount > 0 ? item.Kind is "invoice" or "refund"
        : item.Kind is "bill" or "credit_note";

    private static Proposal? Exact(ProposalRun run, BankLine line)
    {
        var exact = Fitting(run, line).Where(i => i.Due == Math.Abs(line.Amount))
            .Select(i => (Item: i, Evidence: Evidence(line, i)))
            .OrderByDescending(c => c.Evidence.Count)
            .ThenBy(c => c.Item.Date)
            .ToList();
        if (exact.Count == 0)
        {
            return null;
        }

        var best = exact[0];
        var confidence = best.Evidence.Count > 1 ? "high" : exact.Count == 1 ? "medium" : "low";
        return Matched(run, line, best.Item, confidence, best.Evidence, [.. exact.Skip(1).Select(c => c.Item.Number)], null, null);
    }

    private static Proposal? WithWriteOff(ProposalRun run, BankLine line)
    {
        var amount = Math.Abs(line.Amount);
        var near = Fitting(run, line).Where(i => i.Due != amount && Math.Abs(i.Due - amount) <= run.Config.WriteOffMax)
            .OrderBy(i => Math.Abs(i.Due - amount)).ThenBy(i => i.Date).ToList();
        if (near.Count == 0)
        {
            return null;
        }

        var item = near[0];
        var difference = amount - item.Due;
        var evidence = Evidence(line, item);
        evidence[0] = $"{item.Number} is due {ProposalRun.Money(item.Due, item.Currency)}; the bank line differs by {ProposalRun.Money(difference, line.Currency)} {line.Currency} (timbre or rounding)";
        return Matched(run, line, item, near.Count == 1 ? "medium" : "low", evidence, [.. near.Skip(1).Select(i => i.Number)],
            new ProposedDifference("write_off", ProposalRun.Money(difference, line.Currency), run.Context.Accounts.WriteOff?.ToString()),
            run.Context.Accounts.WriteOff is { } account ? new WriteOff(account.Code, Math.Abs(difference), "Écart timbre / arrondi") : null);
    }

    /// <summary>
    /// Paid net of withholding tax: short by 0.5–3 % of the document's total. Several items of one
    /// partner: the oldest dated on or before the line (first in, first out). Never high: a
    /// withholding certificate is needed.
    /// </summary>
    private static Proposal? Withholding(ProposalRun run, BankLine line)
    {
        var amount = Math.Abs(line.Amount);
        var candidates = Fitting(run, line)
            .Where(i => i.Due > amount && (line.PartnerId is null || i.PartnerId == line.PartnerId))
            .Where(i => (i.Due - amount) / (i.Total ?? i.Due) is var ratio && ratio >= run.Config.WithholdingMin && ratio <= run.Config.WithholdingMax)
            .OrderBy(i => i.Date is { } d && d <= line.Date ? 0 : 1).ThenBy(i => i.Date)
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        var item = candidates[0];
        var onePartner = candidates.All(i => i.Partner == item.Partner);
        var difference = item.Due - amount;
        var account = item.Kind is "invoice" ? run.Context.Accounts.CustomerWithholding : run.Context.Accounts.SupplierWithholding;
        var evidence = new List<string>
        {
            $"{item.Number} ({item.Partner}) is due {ProposalRun.Money(item.Due, item.Currency)}; the bank line is {ProposalRun.Money(difference, line.Currency)} short ({difference / (item.Total ?? item.Due):P1} of the total)",
            "probable withholding tax (retenue à la source): get the withholding certificate before reconciling",
        };
        if (candidates.Count > 1)
        {
            evidence.Add(onePartner ? $"{candidates.Count} open items of {item.Partner} fit: the oldest is proposed" : "several partners' items fit");
        }

        return Matched(run, line, item, onePartner ? "medium" : "low", evidence, [.. candidates.Skip(1).Select(i => i.Number)],
            new ProposedDifference("probable_withholding", ProposalRun.Money(difference, line.Currency), account?.ToString()),
            account is null ? null : new WriteOff(account.Code, difference, "Retenue à la source"));
    }

    private static Proposal Matched(ProposalRun run, BankLine line, OpenItem item, string confidence, List<string> evidence,
        IReadOnlyList<string> others, ProposedDifference? difference, WriteOff? writeOff)
    {
        run.UsedDocuments.Add(item.Number);
        var alternatives = others.Concat(Alternatives(run, line, item).Select(i => i.Number)).Distinct().Take(run.Config.MaxAlternatives).ToList();
        var apply = item.MoveLineIds is { Count: > 0 } ids && (difference is null || writeOff is not null)
            ? new ReconcileItem(line.Id, new ReconcileTarget(MoveLineIds: ids), writeOff)
            : null;
        return ProposalRun.Make(line, "document", confidence, item.Number, evidence, alternatives) with
        {
            Difference = difference,
            Apply = apply,
        };
    }

    /// <summary>Open items of the same partner, or within the alternative tolerance of the amount; at most three.</summary>
    private static IEnumerable<OpenItem> Alternatives(ProposalRun run, BankLine line, OpenItem? chosen)
    {
        var amount = Math.Abs(line.Amount);
        var partnerId = chosen?.PartnerId ?? line.PartnerId;
        return Fitting(run, line)
            .Where(i => i.Number != chosen?.Number)
            .Where(i => (partnerId is not null && i.PartnerId == partnerId) || Math.Abs(i.Due - amount) <= amount * run.Config.AlternativeAmountTolerance)
            .OrderBy(i => Math.Abs(i.Due - amount))
            .Take(run.Config.MaxAlternatives);
    }

    private static string Describe(OpenItem item) =>
        $"{item.Number} ({ProposalRun.Money(item.Due, item.Currency)} {item.Currency}{(item.Partner is null ? string.Empty : ", " + item.Partner)})";

    private static List<string> Evidence(BankLine line, OpenItem item)
    {
        var evidence = new List<string> { $"amount {ProposalRun.Money(Math.Abs(line.Amount), line.Currency)} {line.Currency} equals the amount due" };
        var text = $"{line.Label} {line.Reference}".ToUpperInvariant();
        if (text.Contains(item.Number.ToUpperInvariant(), StringComparison.Ordinal))
        {
            evidence.Add($"number {item.Number} in the label or reference");
        }

        if (item.Partner is not null && PartnerWords(item.Partner).Any(w => text.Contains(w, StringComparison.Ordinal)))
        {
            evidence.Add($"partner {item.Partner} named in the label");
        }
        else if (line.PartnerId is not null && line.PartnerId == item.PartnerId)
        {
            evidence.Add($"partner {item.Partner} set on the bank line");
        }

        return evidence;
    }

    private static IEnumerable<string> PartnerWords(string partner) =>
        partner.ToUpperInvariant().Split([' ', '.', ',', '-', '\''], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 4 && !_legalForms.Contains(w));
}
