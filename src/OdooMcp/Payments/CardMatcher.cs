namespace OdooMcp.Payments;

/// <summary>
/// Prepaid card purchases abroad. When the bank profile can read the merchant and the original
/// amount from the label, the bill is the
/// merchant's partner's bill of exactly that foreign amount within the card window, and its payment
/// the one to match, the difference in the card's currency being FX. Without a bill, the line is a missing document,
/// never a random alternative.
/// </summary>
internal static partial class CardMatcher
{
    private const string _fxLabel = "Différence de change";

    public static void Run(ProposalRun run)
    {
        foreach (var line in run.Open.Where(l => run.Category(l) == LineCategory.CardPurchase).ToList())
        {
            run.Set(Propose(run, line));
        }
    }

    private static Proposal Propose(ProposalRun run, BankLine line)
    {
        var card = BankLabels.ParseCardPayment(line.Label, run.Profile);
        var merchant = card?.Merchant ?? line.Partner ?? StripHtml(line.Narration);
        var partner = merchant is null ? null : run.Config.PartnerOfMerchant(merchant) ?? line.Partner;
        if (card is null || partner is null)
        {
            return Missing(line, card, merchant, partner,
                card is null ? "the label carries no merchant or original amount; attach the card extract's merchant with odoo_set_bank_line_partner or the import's partnerHint"
                    : $"merchant {card.Merchant} has no partner alias in the reconciliation configuration (merchants)");
        }

        var bills = run.Context.ForeignBills
            .Where(b => b.Currency == card.Currency && b.Total == card.Amount && BankLabels.PartnerNamed(b.Partner, partner)
                && b.Date is { } date && Math.Abs(date.DayNumber - card.Date.DayNumber) <= run.Config.CardWindowDays)
            .OrderBy(b => Math.Abs(b.Date!.Value.DayNumber - card.Date.DayNumber))
            .ToList();
        if (bills.Count == 0)
        {
            return Missing(line, card, merchant, partner,
                $"no {partner} bill of {card.Amount} {card.Currency} within {run.Config.CardWindowDays} days of {ProposalRun.Day(card.Date)}");
        }

        var bill = bills[0];
        var payment = run.Context.Payments.FirstOrDefault(p => !run.UsedPayments.Contains(p.Id) && p.Direction == "outbound"
            && p.Documents.Any(d => string.Equals(d, bill.Number, StringComparison.OrdinalIgnoreCase) || string.Equals(d, bill.Reference, StringComparison.OrdinalIgnoreCase)));
        var evidence = new List<string>
        {
            $"label: {card.Currency} {card.Amount} at {card.Merchant} on {ProposalRun.Day(card.Date)}",
            $"bill {bill.Number}{(bill.Reference is null ? string.Empty : $" ({bill.Reference})")} of {bill.Partner}: {card.Currency} {bill.Total}, dated {(bill.Date is { } d ? ProposalRun.Day(d) : "?")}",
        };
        var confidence = bills.Count == 1 ? "high" : "medium";
        var alternatives = bills.Skip(1).Take(run.Config.MaxAlternatives).Select(b => b.Number).ToList();
        return payment is not null
            ? WithPayment(run, line, payment, confidence, evidence, alternatives)
            : WithBill(run, line, bill, confidence, evidence, alternatives);
    }

    private static Proposal WithPayment(ProposalRun run, BankLine line, PaymentCandidate payment, string confidence, List<string> evidence, List<string> alternatives)
    {
        run.UsedPayments.Add(payment.Id);
        var difference = Math.Abs(line.Amount) - payment.Amount;
        evidence.Add($"its payment {payment.Name} of {ProposalRun.Money(payment.Amount, payment.Currency)} {payment.Currency} is not matched to a bank line yet");
        var proposal = ProposalRun.Make(line, "payment", confidence, $"{payment.Name} ({payment.Partner})", evidence, alternatives);
        if (payment.Currency != line.Currency || difference == 0)
        {
            return proposal with { Apply = payment.Currency == line.Currency ? new ReconcileItem(line.Id, new ReconcileTarget(PaymentIds: [payment.Id])) : null };
        }

        // The card paid more than the payment recorded: an FX loss; less, a gain.
        var account = difference > 0 ? run.Context.Accounts.FxLoss : run.Context.Accounts.FxGain;
        evidence.Add($"bank {ProposalRun.Money(Math.Abs(line.Amount), line.Currency)} vs payment {ProposalRun.Money(payment.Amount, payment.Currency)}: FX difference {ProposalRun.Money(difference, line.Currency)}");
        return proposal with
        {
            Difference = new ProposedDifference("fx_difference", ProposalRun.Money(difference, line.Currency), account?.ToString()),
            Apply = account is null ? null : new ReconcileItem(line.Id, new ReconcileTarget(PaymentIds: [payment.Id]), new WriteOff(account.Code, Math.Abs(difference), _fxLabel)),
        };
    }

    private static Proposal WithBill(ProposalRun run, BankLine line, ForeignBill bill, string confidence, List<string> evidence, List<string> alternatives)
    {
        if (!bill.Open || run.UsedDocuments.Contains(bill.Number))
        {
            evidence.Add("the bill is already paid and no unmatched payment of it was found: check its payments");
            return ProposalRun.Make(line, "document", "low", bill.Number, evidence, alternatives);
        }

        run.UsedDocuments.Add(bill.Number);
        evidence.Add($"the bill is open; reconciling a {line.Currency} line with a {bill.Currency} bill books the FX difference: do it in the OCA reconciliation screen");
        return ProposalRun.Make(line, "document", confidence == "high" ? "medium" : "low", bill.Number, evidence, alternatives);
    }

    private static Proposal Missing(BankLine line, CardPayment? card, string? merchant, string? partner, string why) =>
        ProposalRun.Make(line, "missing_document", "none", null, [why, "fetch the receipt and record the bill (odoo_create_draft_bill)"]) with
        {
            Card = new CardDetails(
                merchant ?? "unknown",
                partner,
                card?.Currency,
                card?.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                card is null ? ProposalRun.Day(line.Date) : ProposalRun.Day(card.Date)),
        };

    private static string? StripHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var text = System.Net.WebUtility.HtmlDecode(Tags().Replace(html, " ")).Trim();
        return text.Length == 0 ? null : text;
    }

    [System.Text.RegularExpressions.GeneratedRegex("<[^>]+>")]
    private static partial System.Text.RegularExpressions.Regex Tags();
}
