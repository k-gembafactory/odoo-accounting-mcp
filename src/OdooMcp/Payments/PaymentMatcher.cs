namespace OdooMcp.Payments;

/// <summary>
/// Matches bank lines to posted payments not yet matched to a bank line: historical invoices and
/// bills are often recorded with their payments registered, so most lines settle a payment, not
/// an open document. Priority: same journal and the bank reference in the memo; same journal within
/// the window; another journal within the window (wrong_journal); then, after the weak transfers,
/// a small difference (write-off) or a date further away (date_mismatch).
/// </summary>
internal static class PaymentMatcher
{
    private const int _maxCombinationCandidates = 20;

    private sealed record Candidate(BankLine Line, PaymentCandidate Payment, int Rank, int Days, bool SameJournal, bool ReferenceHit);

    /// <summary>Lines a payment may settle: unlabelled ones, supplier refunds and card purchases.</summary>
    private static bool MayBePayment(ProposalRun run, BankLine line) =>
        run.Category(line) is null or LineCategory.SupplierRefund or LineCategory.CardPurchase;

    public static bool Fits(BankLine line, PaymentCandidate payment) =>
        payment.Currency == line.Currency && payment.Direction == (line.Amount > 0 ? "inbound" : "outbound");

    public static void RunExact(ProposalRun run)
    {
        var candidates = run.Open.Where(l => MayBePayment(run, l)).SelectMany(l => Exact(run, l)).Where(c => c.Rank <= 3).ToList();
        foreach (var candidate in candidates.OrderBy(c => c.Rank).ThenBy(c => c.Days))
        {
            if (run.Results.ContainsKey(candidate.Line.Id) || run.UsedPayments.Contains(candidate.Payment.Id))
            {
                continue;
            }

            var rivals = candidates.Where(c => c.Line.Id == candidate.Line.Id && c.Payment.Id != candidate.Payment.Id && c.Rank <= 2).ToList();
            var confidence = candidate.Rank switch
            {
                1 => "high",
                2 => rivals.Count == 0 ? "high" : "medium",
                _ => "medium",
            };
            Assign(run, candidate, confidence, [.. candidates.Where(c => c.Line.Id == candidate.Line.Id && c.Payment.Id != candidate.Payment.Id).Select(c => c.Payment.Name)]);
        }
    }

    /// <summary>Rank 4 (a date further than the window) and single payments within the write-off tolerance.</summary>
    public static void RunLoose(ProposalRun run)
    {
        foreach (var line in run.Open.Where(l => MayBePayment(run, l)).ToList())
        {
            if (WithWriteOff(run, line) is { } writeOff)
            {
                run.Set(writeOff);
            }
        }

        var far = run.Open.Where(l => MayBePayment(run, l)).SelectMany(l => Exact(run, l)).Where(c => c.Rank == 4).ToList();
        foreach (var candidate in far.OrderBy(c => c.Days))
        {
            if (!run.Results.ContainsKey(candidate.Line.Id) && !run.UsedPayments.Contains(candidate.Payment.Id))
            {
                Assign(run, candidate, "low", [.. far.Where(c => c.Line.Id == candidate.Line.Id && c.Payment.Id != candidate.Payment.Id).Select(c => c.Payment.Name)]);
            }
        }
    }

    /// <summary>2–3 payments of one partner, within the window, adding up exactly to the line (Orange 34.200 + 34.200).</summary>
    public static void RunCombinations(ProposalRun run)
    {
        foreach (var line in run.Open.Where(l => MayBePayment(run, l)).ToList())
        {
            var target = Math.Abs(line.Amount);
            var groups = run.Context.Payments
                .Where(p => !run.UsedPayments.Contains(p.Id) && Fits(line, p) && p.PartnerId is not null && p.Amount < target
                    && Math.Abs(p.Date.DayNumber - line.Date.DayNumber) <= run.Config.PaymentWindowDays)
                .GroupBy(p => p.PartnerId);
            var found = groups.SelectMany(g => Subsets([.. g.OrderBy(p => p.Date).Take(_maxCombinationCandidates)], target)).ToList();
            if (found.Count == 0)
            {
                continue;
            }

            var best = found.OrderByDescending(s => s.All(p => ProposalRun.SameJournal(line, p.JournalCode, p.Journal))).ThenBy(s => s.Count).First();
            var sameJournal = best.All(p => ProposalRun.SameJournal(line, p.JournalCode, p.Journal));
            var confidence = found.Count == 1 && sameJournal ? "high" : found.Count == 1 ? "medium" : "low";
            run.UsedPayments.UnionWith(best.Select(p => p.Id));
            run.Set(ProposalRun.Make(line, "payment", confidence, string.Join(" + ", best.Select(Describe)),
                [$"{best.Count} payments of {best[0].Partner} add up to {ProposalRun.Money(target, line.Currency)} {line.Currency}: {string.Join(" + ", best.Select(p => ProposalRun.Money(p.Amount, p.Currency)))}",
                 $"all within {run.Config.PaymentWindowDays} days of the bank date"],
                [.. found.Where(s => s != best).Take(run.Config.MaxAlternatives).Select(s => string.Join(" + ", s.Select(p => p.Name)))]) with
            {
                Flags = sameJournal ? [] : ["wrong_journal"],
                Apply = new ReconcileItem(line.Id, new ReconcileTarget(PaymentIds: [.. best.Select(p => p.Id)])),
            });
        }
    }

    private static IEnumerable<Candidate> Exact(ProposalRun run, BankLine line)
    {
        var reference = BankLabels.NormalizeReference(line.Reference, run.Profile);
        foreach (var payment in run.Context.Payments.Where(p => !run.UsedPayments.Contains(p.Id) && Fits(line, p) && p.Amount == Math.Abs(line.Amount)))
        {
            var days = Math.Abs(payment.Date.DayNumber - line.Date.DayNumber);
            var sameJournal = ProposalRun.SameJournal(line, payment.JournalCode, payment.Journal);
            var hit = BankLabels.MentionsReference(payment.Memo, reference) || BankLabels.MentionsReference(payment.Name, reference);
            var rank = (sameJournal, hit, days <= run.Config.PaymentWindowDays) switch
            {
                (true, true, _) => 1,
                (true, false, true) => 2,
                (false, _, true) or (false, true, _) => 3,
                _ when days <= run.Config.PaymentMaxDays => 4,
                _ => 0,
            };
            if (rank > 0)
            {
                yield return new Candidate(line, payment, rank, days, sameJournal, hit);
            }
        }
    }

    private static void Assign(ProposalRun run, Candidate candidate, string confidence, IReadOnlyList<string> alternatives)
    {
        var (line, payment) = (candidate.Line, candidate.Payment);
        var evidence = new List<string> { $"amount {ProposalRun.Money(Math.Abs(line.Amount), line.Currency)} {line.Currency} equals payment {payment.Name}" };
        if (candidate.ReferenceHit)
        {
            evidence.Add($"bank reference {BankLabels.NormalizeReference(line.Reference, run.Profile)} in the payment's memo");
        }

        evidence.Add(candidate.SameJournal ? $"same journal {line.Journal}" : $"payment recorded on {payment.Journal}, the money moved on {line.Journal}");
        evidence.Add($"payment dated {ProposalRun.Day(payment.Date)}, bank {ProposalRun.Day(line.Date)} ({candidate.Days} day{(candidate.Days == 1 ? string.Empty : "s")})");
        if (line.PartnerId is not null && line.PartnerId == payment.PartnerId)
        {
            evidence.Add($"the bank line's partner is {payment.Partner}");
        }

        var flags = new List<string>();
        if (!candidate.SameJournal)
        {
            flags.Add("wrong_journal");
        }

        if (candidate.Days > run.Config.PaymentWindowDays)
        {
            flags.Add("date_mismatch");
        }

        run.UsedPayments.Add(payment.Id);
        run.Set(ProposalRun.Make(line, "payment", confidence, Describe(payment), evidence, [.. alternatives.Take(run.Config.MaxAlternatives)]) with
        {
            Flags = flags,
            Apply = new ReconcileItem(line.Id, new ReconcileTarget(PaymentIds: [payment.Id])),
        });
    }

    private static Proposal? WithWriteOff(ProposalRun run, BankLine line)
    {
        var target = Math.Abs(line.Amount);
        var near = run.Context.Payments
            .Where(p => !run.UsedPayments.Contains(p.Id) && Fits(line, p) && p.Amount != target && Math.Abs(p.Amount - target) <= run.Config.WriteOffMax
                && Math.Abs(p.Date.DayNumber - line.Date.DayNumber) <= run.Config.PaymentWindowDays)
            .OrderByDescending(p => ProposalRun.SameJournal(line, p.JournalCode, p.Journal))
            .ThenBy(p => Math.Abs(p.Date.DayNumber - line.Date.DayNumber))
            .ToList();
        if (near.Count == 0)
        {
            return null;
        }

        var payment = near[0];
        var difference = target - payment.Amount;
        var account = run.Context.Accounts.WriteOff;
        run.UsedPayments.Add(payment.Id);
        return ProposalRun.Make(line, "payment", near.Count == 1 ? "medium" : "low", Describe(payment),
            [$"payment {payment.Name} of {ProposalRun.Money(payment.Amount, payment.Currency)} differs by {ProposalRun.Money(difference, line.Currency)} {line.Currency} (timbre or rounding)",
             $"payment dated {ProposalRun.Day(payment.Date)}, bank {ProposalRun.Day(line.Date)}"],
            [.. near.Skip(1).Take(run.Config.MaxAlternatives).Select(p => p.Name)]) with
        {
            Flags = ProposalRun.SameJournal(line, payment.JournalCode, payment.Journal) ? [] : ["wrong_journal"],
            Difference = new ProposedDifference("write_off", ProposalRun.Money(difference, line.Currency), account?.ToString()),
            Apply = account is null ? null : new ReconcileItem(line.Id, new ReconcileTarget(PaymentIds: [payment.Id]), new WriteOff(account.Code, Math.Abs(difference), "Écart timbre / arrondi")),
        };
    }

    private static IEnumerable<List<PaymentCandidate>> Subsets(List<PaymentCandidate> payments, decimal target)
    {
        for (var i = 0; i < payments.Count; i++)
        {
            for (var j = i + 1; j < payments.Count; j++)
            {
                var two = payments[i].Amount + payments[j].Amount;
                if (two == target)
                {
                    yield return [payments[i], payments[j]];
                }

                for (var k = j + 1; k < payments.Count && two < target; k++)
                {
                    if (two + payments[k].Amount == target)
                    {
                        yield return [payments[i], payments[j], payments[k]];
                    }
                }
            }
        }
    }

    private static string Describe(PaymentCandidate payment) =>
        payment.Partner is null ? payment.Name : $"{payment.Name} ({payment.Partner})";
}
