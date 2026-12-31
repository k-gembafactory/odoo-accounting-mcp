using System.Globalization;

namespace OdooMcp.Payments;

/// <summary>
/// Transfers between the company's own accounts, always searched across every bank journal. Strong
/// pairs (same bank operation, same FX deal, card top-up labels on both sides) run before
/// payments; weak ones (equal opposite amounts, or a foreign-currency account against a local one at Odoo's rate) after.
/// </summary>
internal static class TransferMatcher
{
    private sealed record Pair(BankLine A, BankLine B, string Confidence, string Evidence, int Days);

    /// <summary>Categories that may take part in a transfer; every other labelled line is a fee, cash, tax or purchase.</summary>
    private static bool MayTransfer(ProposalRun run, BankLine line) =>
        run.Category(line) is null or LineCategory.TransferOut or LineCategory.TransferIn or LineCategory.FxDeal;

    public static void RunStrong(ProposalRun run) => Assign(run, Candidates(run, Strong));

    public static void RunWeak(ProposalRun run) => Assign(run, Candidates(run, Weak));

    private static List<Pair> Candidates(ProposalRun run, Func<ProposalRun, BankLine, BankLine, Pair?> rule)
    {
        var open = run.Open.Where(l => MayTransfer(run, l)).ToList();
        var pairs = new List<Pair>();
        for (var i = 0; i < open.Count; i++)
        {
            for (var j = i + 1; j < open.Count; j++)
            {
                var (a, b) = (open[i], open[j]);
                if (a.Journal != b.Journal && Math.Sign(a.Amount) != Math.Sign(b.Amount) && rule(run, a, b) is { } pair)
                {
                    pairs.Add(pair);
                }
            }
        }

        return pairs;
    }

    private static Pair? Strong(ProposalRun run, BankLine a, BankLine b)
    {
        var days = Math.Abs(a.Date.DayNumber - b.Date.DayNumber);
        if (days > run.Config.TransferWindowDays)
        {
            return null;
        }

        if (BankLabels.ShareOperation(a, b, run.Profile))
        {
            return new Pair(a, b, "high", $"same bank operation {BankLabels.NormalizeReference(a.Reference, run.Profile)} on {a.Journal} and {b.Journal}", days);
        }

        var token = run.Profile.DealToken;
        var deal = token is null ? null : token.Matches($"{a.Label} {a.Reference}").Select(m => m.Value)
            .Intersect(token.Matches($"{b.Label} {b.Reference}").Select(m => m.Value)).FirstOrDefault();
        if (deal is not null)
        {
            return new Pair(a, b, "high", $"same deal {deal} on {a.Journal} and {b.Journal}", days);
        }

        var topUp = new[] { run.Category(a), run.Category(b) };
        return topUp.Contains(LineCategory.TransferOut) && topUp.Contains(LineCategory.TransferIn) && a.Currency == b.Currency && Math.Abs(a.Amount) == Math.Abs(b.Amount)
            ? new Pair(a, b, "high", $"prepaid card top-up of {ProposalRun.Money(Math.Abs(a.Amount), a.Currency)} {a.Currency} on both accounts", days)
            : null;
    }

    private static Pair? Weak(ProposalRun run, BankLine a, BankLine b)
    {
        var days = Math.Abs(a.Date.DayNumber - b.Date.DayNumber);
        if (a.Currency == b.Currency && Math.Abs(a.Amount) == Math.Abs(b.Amount) && days <= run.Config.TransferWindowDays)
        {
            return new Pair(a, b, "medium",
                $"opposite amounts of {ProposalRun.Money(Math.Abs(a.Amount), a.Currency)} {a.Currency} on {a.Journal} and {b.Journal} within {days} day{(days == 1 ? string.Empty : "s")}", days);
        }

        // A foreign-currency account and a company-currency one: compare at Odoo's rate of the day.
        var (foreign, local) = run.Role(a) == JournalRole.BankForeign && run.Role(b) != JournalRole.BankForeign ? (a, b)
            : run.Role(b) == JournalRole.BankForeign && run.Role(a) != JournalRole.BankForeign ? (b, a)
            : (null, null);
        if (foreign is null || local is null || days > run.Config.FxTransferWindowDays || run.Rate(foreign.Currency, foreign.Date) is not { } odooRate || odooRate <= 0)
        {
            return null;
        }

        var implied = Math.Abs(local.Amount) / Math.Abs(foreign.Amount);
        var gap = implied / odooRate - 1;
        return Math.Abs(gap) <= run.Config.FxRateTolerance
            ? new Pair(a, b, "medium", string.Create(CultureInfo.InvariantCulture,
                $"{foreign.Journal} {ProposalRun.Money(foreign.Amount, foreign.Currency)} {foreign.Currency} and {local.Journal} {ProposalRun.Money(local.Amount, local.Currency)} {local.Currency} within {days} day(s): implied rate {implied:0.0000}, Odoo's {odooRate:0.0000} ({gap:+0.0%;-0.0%})"), days)
            : null;
    }

    private static void Assign(ProposalRun run, List<Pair> pairs)
    {
        foreach (var pair in pairs.OrderBy(p => p.Confidence == "high" ? 0 : 1).ThenBy(p => p.Days))
        {
            if (run.Results.ContainsKey(pair.A.Id) || run.Results.ContainsKey(pair.B.Id))
            {
                continue;
            }

            // Applied once, from the outgoing line: odoo_reconcile_bank_lines then reconciles both.
            var (from, to) = pair.A.Amount < 0 ? (pair.A, pair.B) : (pair.B, pair.A);
            run.Set(ProposalRun.Make(from, "internal_transfer", pair.Confidence, $"line {to.Id} on {to.Journal}", [pair.Evidence]) with
            {
                Apply = new ReconcileItem(from.Id, new ReconcileTarget(InternalLineId: to.Id)),
            });
            run.Set(ProposalRun.Make(to, "internal_transfer", pair.Confidence, $"line {from.Id} on {from.Journal}",
                [pair.Evidence, $"applied together with line {from.Id}"]));
        }
    }
}
