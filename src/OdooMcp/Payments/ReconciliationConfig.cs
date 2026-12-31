using System.Text.Json;
using System.Text.RegularExpressions;

// Merchant patterns come from the company configuration: they are built at run time on purpose.
#pragma warning disable SYSLIB1045

namespace OdooMcp.Payments;

/// <summary>A card merchant as the bank prints it, and the Odoo partner it is.</summary>
public sealed record MerchantAlias(Regex Pattern, string Partner);

/// <summary>
/// The company's reconciliation settings: which bank profile its statements follow, which journals
/// are prepaid cards, the account codes the rules book to, card merchant aliases and tolerances.
/// None of it is in the repository: it is read at startup from a JSON file (or inline JSON) named by
/// <see cref="Variable"/>; <c>reconciliation.example.json</c> documents the format. Without
/// it the server still works: no bank profile, no aliases, the chart's usual account families, and
/// tax, withholding and write-off accounts "not configured". Accounts are lists of code patterns
/// tried in order; an empty list means not configured. FX gain and loss and the internal transfer
/// account come from the company's settings in Odoo, journals' IBANs from their bank account.
/// </summary>
public sealed record ReconciliationConfig
{
    public const string Variable = "ODOO_MCP_RECONCILIATION_CONFIG";

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ReconciliationConfig Default { get; } = new();

    public BankProfile Profile { get; init; } = BankProfile.None;

    /// <summary>Codes of the journals that are prepaid cards; every other bank journal is local or foreign by its currency.</summary>
    public IReadOnlyList<string> CardJournals { get; init; } = [];

    public IReadOnlyList<MerchantAlias> Merchants { get; init; } = [];

    public IReadOnlyList<string> BankFeeAccount { get; init; } = ["627%"];

    public IReadOnlyList<string> FeeVatAccount { get; init; } = ["4366%"];

    public IReadOnlyList<string> InterestAccount { get; init; } = ["651%"];

    public IReadOnlyList<string> CashAccount { get; init; } = ["541%"];

    public IReadOnlyList<string> TaxPaymentAccount { get; init; } = [];

    /// <summary>Withholding tax a customer kept on a receipt.</summary>
    public IReadOnlyList<string> CustomerWithholdingAccount { get; init; } = [];

    /// <summary>Withholding tax kept on a supplier payment, to pay to the State.</summary>
    public IReadOnlyList<string> SupplierWithholdingAccount { get; init; } = [];

    /// <summary>Small differences (timbre, rounding) of at most <see cref="WriteOffMax"/>.</summary>
    public IReadOnlyList<string> WriteOffAccount { get; init; } = [];

    /// <summary>VAT included in bank commissions; defaults to the bank profile's.</summary>
    public decimal? VatRate { get; init; }

    public int PaymentWindowDays { get; init; } = 10;

    /// <summary>Beyond this, an equal amount is no longer proposed even with low confidence.</summary>
    public int PaymentMaxDays { get; init; } = 180;

    public int CardWindowDays { get; init; } = 7;

    public int TransferWindowDays { get; init; } = 3;

    public int FxTransferWindowDays { get; init; } = 1;

    public decimal FxRateTolerance { get; init; } = 0.03m;

    public decimal WriteOffMax { get; init; } = 1.000m;

    public decimal WithholdingMin { get; init; } = 0.005m;

    public decimal WithholdingMax { get; init; } = 0.03m;

    public decimal AlternativeAmountTolerance { get; init; } = 0.05m;

    public int MaxAlternatives { get; init; } = 3;

    public decimal? EffectiveVatRate => VatRate ?? Profile.VatRate;

    public JournalRole RoleOf(string? journalCode, string currency, string companyCurrency) =>
        journalCode is not null && CardJournals.Contains(journalCode, StringComparer.OrdinalIgnoreCase) ? JournalRole.Card
        : string.IsNullOrEmpty(companyCurrency) || currency == companyCurrency ? JournalRole.BankLocal
        : JournalRole.BankForeign;

    /// <summary>The Odoo partner name of a card merchant, or null when no alias fits.</summary>
    public string? PartnerOfMerchant(string merchant) =>
        Merchants.FirstOrDefault(m => m.Pattern.IsMatch(merchant.Trim()))?.Partner;

    /// <summary>Reads the configuration named by <see cref="Variable"/>: a file path, or the JSON itself. Empty: the defaults.</summary>
    public static (ReconciliationConfig? Config, IReadOnlyList<string> Errors) Load(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return (Default, []);
        }

        string json;
        try
        {
            json = value.TrimStart().StartsWith('{') ? value : File.ReadAllText(value.Trim());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, [$"{Variable}: cannot read '{value.Trim()}': {exception.Message}"]);
        }

        try
        {
            return FromDto(JsonSerializer.Deserialize<ConfigDto>(json, _json) ?? new ConfigDto());
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or RegexParseException)
        {
            return (null, [$"{Variable}: invalid configuration: {exception.Message}"]);
        }
    }

    private static (ReconciliationConfig?, IReadOnlyList<string>) FromDto(ConfigDto dto)
    {
        var profileName = dto.BankProfile ?? BankProfile.None.Name;
        if (!BankProfile.BuiltIn.TryGetValue(profileName, out var profile))
        {
            return (null, [$"{Variable}: unknown bankProfile '{profileName}' (known: {string.Join(", ", BankProfile.BuiltIn.Keys)})"]);
        }

        var d = Default;
        var a = dto.Accounts ?? new AccountsDto();
        var t = dto.Tolerances ?? new TolerancesDto();
        return (new ReconciliationConfig
        {
            Profile = profile,
            CardJournals = dto.CardJournals ?? [],
            Merchants = [.. (dto.Merchants ?? []).Select(m => new MerchantAlias(
                new Regex(m.Pattern ?? throw new ArgumentException("a merchant has no pattern"), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)),
                m.Partner ?? throw new ArgumentException($"merchant '{m.Pattern}' has no partner")))],
            BankFeeAccount = a.BankFee ?? d.BankFeeAccount,
            FeeVatAccount = a.FeeVat ?? d.FeeVatAccount,
            InterestAccount = a.Interest ?? d.InterestAccount,
            CashAccount = a.Cash ?? d.CashAccount,
            TaxPaymentAccount = a.TaxPayment ?? d.TaxPaymentAccount,
            CustomerWithholdingAccount = a.CustomerWithholding ?? d.CustomerWithholdingAccount,
            SupplierWithholdingAccount = a.SupplierWithholding ?? d.SupplierWithholdingAccount,
            WriteOffAccount = a.WriteOff ?? d.WriteOffAccount,
            VatRate = dto.VatRate,
            PaymentWindowDays = t.PaymentWindowDays ?? d.PaymentWindowDays,
            PaymentMaxDays = t.PaymentMaxDays ?? d.PaymentMaxDays,
            CardWindowDays = t.CardWindowDays ?? d.CardWindowDays,
            TransferWindowDays = t.TransferWindowDays ?? d.TransferWindowDays,
            FxTransferWindowDays = t.FxTransferWindowDays ?? d.FxTransferWindowDays,
            FxRateTolerance = t.FxRateTolerance ?? d.FxRateTolerance,
            WriteOffMax = t.WriteOffMax ?? d.WriteOffMax,
            WithholdingMin = t.WithholdingMin ?? d.WithholdingMin,
            WithholdingMax = t.WithholdingMax ?? d.WithholdingMax,
        }, []);
    }

    private sealed class ConfigDto
    {
        public string? BankProfile { get; set; }

        public List<string>? CardJournals { get; set; }

        public AccountsDto? Accounts { get; set; }

        public List<MerchantDto>? Merchants { get; set; }

        public decimal? VatRate { get; set; }

        public TolerancesDto? Tolerances { get; set; }
    }

    private sealed class AccountsDto
    {
        public List<string>? BankFee { get; set; }

        public List<string>? FeeVat { get; set; }

        public List<string>? Interest { get; set; }

        public List<string>? Cash { get; set; }

        public List<string>? TaxPayment { get; set; }

        public List<string>? CustomerWithholding { get; set; }

        public List<string>? SupplierWithholding { get; set; }

        public List<string>? WriteOff { get; set; }
    }

    private sealed class MerchantDto
    {
        public string? Pattern { get; set; }

        public string? Partner { get; set; }
    }

    private sealed class TolerancesDto
    {
        public int? PaymentWindowDays { get; set; }

        public int? PaymentMaxDays { get; set; }

        public int? CardWindowDays { get; set; }

        public int? TransferWindowDays { get; set; }

        public int? FxTransferWindowDays { get; set; }

        public decimal? FxRateTolerance { get; set; }

        public decimal? WriteOffMax { get; set; }

        public decimal? WithholdingMin { get; set; }

        public decimal? WithholdingMax { get; set; }
    }
}
