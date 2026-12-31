namespace OdooMcp.Payments;

/// <summary>
/// Classifies lines by label, journal and reference group, and books those that need no
/// counterpart document: fees (split when the amount includes VAT), VAT, interest, cash
/// withdrawals and tax debits. Grouping first is what keeps a transfer fee from being read as a
/// payment, and a payment from being read as a fee.
/// </summary>
internal static class LabelClassifier
{
    private const decimal _vatMatchTolerance = 0.01m;

    public static void Run(ProposalRun run)
    {
        foreach (var line in run.Lines)
        {
            var rule = run.Profile.LabelRules.FirstOrDefault(r => r.Applies(run.Role(line), line.Amount, line.Label.Trim()));
            if (rule is not null)
            {
                run.Categories[line.Id] = rule.Category;
            }
        }

        foreach (var group in ReferenceGroups(run.Lines, run.Profile))
        {
            MarkSmallTransferFees(run, group);
            MarkVatInFeeGroup(run, group);
            SplitForeignWithdrawal(run, group);
        }

        foreach (var line in run.Lines)
        {
            if (Book(run, line) is { } proposal)
            {
                run.Set(proposal);
            }
        }
    }

    /// <summary>Lines of one journal sharing a normalised reference, two or more.</summary>
    private static IEnumerable<List<BankLine>> ReferenceGroups(IEnumerable<BankLine> lines, BankProfile profile) =>
        lines.Select(l => (Line: l, Key: BankLabels.NormalizeReference(l.Reference, profile)))
            .Where(x => x.Key is not null)
            .GroupBy(x => (x.Line.Journal, x.Key))
            .Select(g => g.Select(x => x.Line).ToList())
            .Where(g => g.Count > 1);

    /// <summary>Old format: a small debit sharing its reference with a transfer or direct debit is that operation's fee, VAT included.</summary>
    private static void MarkSmallTransferFees(ProposalRun run, List<BankLine> group)
    {
        var main = group.MaxBy(l => Math.Abs(l.Amount))!;
        if (run.Profile.SmallFeeMainLabel is not { } mainLabel || !mainLabel.IsMatch(main.Label.Trim()))
        {
            return;
        }

        foreach (var line in group.Where(l => l.Id != main.Id && l.Amount < 0 && -l.Amount <= run.Profile.SmallFeeMax))
        {
            run.Categories[line.Id] = LineCategory.FeeInclVat;
        }
    }

    /// <summary>Two fee lines with one reference, one 19 % of the other (FRAIS TENUE 20.000 and 3.800): the small one is the VAT.</summary>
    private static void MarkVatInFeeGroup(ProposalRun run, List<BankLine> group)
    {
        if (run.Config.EffectiveVatRate is not { } rate)
        {
            return;
        }

        var fees = group.Where(l => run.Category(l) == LineCategory.Fee).ToList();
        foreach (var line in fees)
        {
            var decimals = ProposalRun.Decimals(line.Currency);
            if (fees.Any(other => other.Id != line.Id
                && Math.Round(other.Amount * rate, decimals, MidpointRounding.AwayFromZero) == line.Amount))
            {
                run.Categories[line.Id] = LineCategory.Vat;
            }
        }
    }

    /// <summary>RETRAIT DEVISE: the largest line is the withdrawal; of the others, one 19 % of another is VAT, the rest commission.</summary>
    private static void SplitForeignWithdrawal(ProposalRun run, List<BankLine> group)
    {
        var lines = group.Where(l => run.Category(l) == LineCategory.CashForeignGroup).OrderBy(l => l.Amount).ToList();
        if (lines.Count == 0)
        {
            return;
        }

        run.Categories[lines[0].Id] = LineCategory.Cash;
        var others = lines.Skip(1).ToList();
        var rate = run.Config.EffectiveVatRate ?? 0m;
        foreach (var line in others)
        {
            var isVat = rate > 0 && others.Any(o => o.Id != line.Id && Math.Abs(o.Amount * rate - line.Amount) <= _vatMatchTolerance);
            run.Categories[line.Id] = isVat ? LineCategory.Vat : LineCategory.Fee;
        }
    }

    private static Proposal? Book(ProposalRun run, BankLine line)
    {
        var accounts = run.Context.Accounts with
        {
            BankFees = run.Context.Accounts.BankFees ?? run.Context.BankFees,
            FeeVat = run.Context.Accounts.FeeVat ?? run.Context.FeeVat,
        };
        return run.Category(line) switch
        {
            LineCategory.FeeInclVat => FeeWithVat(run, line, accounts),
            LineCategory.Fee => ToAccount(line, "bank_fee", accounts.BankFees, run.Config.BankFeeAccount, "label is a bank fee before VAT"),
            LineCategory.Vat => ToAccount(line, "fee_vat", accounts.FeeVat, run.Config.FeeVatAccount, VatEvidence(run, line)),
            LineCategory.Interest => ToAccount(line, "interest", accounts.Interest, run.Config.InterestAccount, "label is overdraft interest"),
            LineCategory.Cash or LineCategory.CashForeignGroup => ToAccount(line, "cash_withdrawal", accounts.Cash, run.Config.CashAccount, CashEvidence(run, line)),
            LineCategory.TaxPayment => ToAccount(line, "tax_payment", accounts.TaxPayment, run.Config.TaxPaymentAccount,
                "label is a tax or administration direct debit: no bill is proposed"),
            _ => null,
        };
    }

    private static string VatEvidence(ProposalRun run, BankLine line) =>
        line.Label.TrimStart().StartsWith("TVA", StringComparison.OrdinalIgnoreCase)
            ? "label is VAT on a bank commission"
            : $"{ProposalRun.Money(-line.Amount, line.Currency)} is {run.Config.EffectiveVatRate:P0} of another commission with reference {line.Reference}: its VAT";

    private static string CashEvidence(ProposalRun run, BankLine line) =>
        line.Label.TrimStart().StartsWith("RETRAIT DEVISE", StringComparison.OrdinalIgnoreCase)
            ? "largest line of a foreign-currency withdrawal: the cash itself"
            : "label is a cash withdrawal";

    private static Proposal FeeWithVat(ProposalRun run, BankLine line, ProposalAccounts accounts)
    {
        if (run.Config.EffectiveVatRate is not { } rate)
        {
            return ToAccount(line, "bank_fee", accounts.BankFees, run.Config.BankFeeAccount, "commission including VAT; no VAT rate configured, so it is not split");
        }

        var decimals = ProposalRun.Decimals(line.Currency);
        var (fee, vat) = BankLabels.SplitVat(-line.Amount, rate, decimals);
        var why = line.Label.TrimStart().StartsWith("ACHAT TPE", StringComparison.OrdinalIgnoreCase)
            ? $"FX commission on the prepaid card purchase with reference {line.Reference}, VAT included"
            : line.Label.TrimStart().StartsWith("COM TVA", StringComparison.OrdinalIgnoreCase)
                ? "commission including VAT"
                : $"transfer fee sharing reference {line.Reference} with the transfer, VAT included";
        var evidence = new List<string> { why, $"{ProposalRun.Money(fee, line.Currency)} fee + {ProposalRun.Money(vat, line.Currency)} VAT ({rate:P0})" };
        if (accounts.BankFees is null || accounts.FeeVat is null)
        {
            evidence.Add($"no account found for {(accounts.BankFees is null ? string.Join("/", run.Config.BankFeeAccount) : string.Join("/", run.Config.FeeVatAccount))}");
            return ProposalRun.Make(line, "bank_fee", "high", null, evidence);
        }

        return ProposalRun.Make(line, "bank_fee", "high",
            $"{accounts.BankFees} {ProposalRun.Money(fee, line.Currency)} + {accounts.FeeVat} {ProposalRun.Money(vat, line.Currency)}", evidence) with
        {
            Apply = new ReconcileItem(line.Id, new ReconcileTarget(Account: accounts.BankFees.Code), new WriteOff(accounts.FeeVat.Code, vat, "TVA sur commission")),
        };
    }

    private static Proposal ToAccount(BankLine line, string kind, LedgerAccount? account, IReadOnlyList<string> codes, string evidence)
    {
        if (account is null)
        {
            var missing = codes.Count == 0 ? "no account configured for it" : $"no account with code {string.Join(", ", codes)} found";
            return ProposalRun.Make(line, kind, "high", null, [evidence, missing]);
        }

        return ProposalRun.Make(line, kind, "high", account.ToString(), [evidence]) with
        {
            Apply = new ReconcileItem(line.Id, new ReconcileTarget(Account: account.Code)),
        };
    }
}
