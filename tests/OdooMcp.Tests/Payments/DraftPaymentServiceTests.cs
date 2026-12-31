using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Payments;
using OdooMcp.Tests.Invoices;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Payments;

/// <summary>OMCB-04: prepare a draft payment against an invoice or a bill.</summary>
public sealed class DraftPaymentServiceTests
{
    private static string Move(string type = "out_invoice", string state = "posted", string paymentState = "not_paid", decimal residual = 1190m, int currency = 131, string currencyName = "TND") => $$"""
        [{"id": 4, "name": "INV-2026-00012", "move_type": "{{type}}", "state": "{{state}}", "payment_state": "{{paymentState}}",
          "amount_residual": {{residual}}, "currency_id": [{{currency}}, "{{currencyName}}"], "commercial_partner_id": [13, "Client Alpha SARL"]}]
        """;

    private const string _journals = """
        [{"id": 6, "name": "Bank TND", "code": "BNK1", "type": "bank", "currency_id": false, "bank_account_id": [3, "TN5900000000000000000001"]},
         {"id": 7, "name": "Bank EUR", "code": "BNK2", "type": "bank", "currency_id": [126, "EUR"], "bank_account_id": [4, "TN5900000000000000000002"]},
         {"id": 8, "name": "Caisse", "code": "CSH1", "type": "cash", "currency_id": false, "bank_account_id": false}]
        """;

    private const string _payment = """
        [{"id": 40, "name": false, "state": "draft", "amount": 1190.0, "currency_id": [131, "TND"], "journal_id": [6, "Bank TND"],
          "date": "2026-11-28", "memo": "INV-2026-00012", "partner_id": [13, "Client Alpha SARL"], "payment_type": "inbound"}]
        """;

    private static StubHttpHandler Odoo(string move) => new((request, _) =>
    {
        var response = request.Uri.AbsolutePath switch
        {
            "/json/2/account.move/search_read" => move,
            "/json/2/account.journal/search_read" => _journals,
            "/json/2/res.company/search_read" => """[{"id": 1, "currency_id": [131, "TND"]}]""",
            "/json/2/account.payment/create" => "[40]",
            "/json/2/account.payment/message_post" => "[600]",
            "/json/2/account.payment/search_read" => _payment,
            "/json/2/res.currency/search_read" => InvoiceFixtures.Currencies,
            _ => "[]",
        };
        return Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, response));
    });

    private static readonly FixedTimeProvider _clock = new(new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero));

    private static DraftPaymentService Service(StubHttpHandler odoo) => new(TestOdoo.Client(odoo), _clock, TestSettings.Create());

    private static JsonElement Created(StubHttpHandler odoo) =>
        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/account.payment/create").Body!).RootElement.GetProperty("vals_list")[0].Clone();

    private static bool WasCreated(StubHttpHandler odoo) => odoo.Requests.Any(r => r.Uri.AbsolutePath == "/json/2/account.payment/create");

    [Fact]
    public async Task CreateAsync_CustomerInvoice_CreatesADraftReceiptLinkedToIt()
    {
        var odoo = Odoo(Move());

        await Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 1190m, "Bank TND", new DateOnly(2026, 11, 28)), CancellationToken.None);

        Created(odoo).GetRawText().Should().Be(
            """{"payment_type":"inbound","partner_type":"customer","partner_id":13,"amount":1190,"journal_id":6,"date":"2026-11-28","memo":"INV-2026-00012","invoice_ids":[[6,0,[4]]]}""");
    }

    [Fact]
    public async Task CreateAsync_SupplierBill_CreatesADraftOutgoingPayment()
    {
        var odoo = Odoo(Move(type: "in_invoice"));

        await Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 500m, "Bank TND"), CancellationToken.None);

        new { Type = Created(odoo).GetProperty("payment_type").GetString(), Partner = Created(odoo).GetProperty("partner_type").GetString() }
            .Should().BeEquivalentTo(new { Type = "outbound", Partner = "supplier" });
    }

    [Theory]
    [InlineData("out_refund", "outbound", "customer")]
    [InlineData("in_refund", "inbound", "supplier")]
    public async Task CreateAsync_Refunds_GoTheOtherWay(string moveType, string paymentType, string partnerType)
    {
        var odoo = Odoo(Move(type: moveType));

        await Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 100m, "Bank TND"), CancellationToken.None);

        new { Type = Created(odoo).GetProperty("payment_type").GetString(), Partner = Created(odoo).GetProperty("partner_type").GetString() }
            .Should().BeEquivalentTo(new { Type = paymentType, Partner = partnerType });
    }

    [Fact]
    public async Task CreateAsync_NoDate_UsesTodayInTunis()
    {
        var odoo = Odoo(Move());

        await Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 100m, "Bank TND"), CancellationToken.None);

        Created(odoo).GetProperty("date").GetString().Should().Be("2026-11-28");
    }

    [Fact]
    public async Task CreateAsync_Success_ReturnsTheDraftAndExplainsTheNextSteps()
    {
        var result = await Service(Odoo(Move())).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 1190m, "Bank TND"), CancellationToken.None);

        new { result.Payment.State, result.Payment.Amount, result.Payment.Journal, result.Link, result.Message }.Should().BeEquivalentTo(new
        {
            State = "draft",
            Amount = "1190.000",
            Journal = "Bank TND",
            Link = "https://odoo.test.local/odoo/action-account.action_account_payments/40",
            Message = "Draft payment created. Confirming it in Odoo posts it; it then still needs matching on INV-2026-00012 " +
                "(Outstanding payments → Add) or through bank reconciliation before the invoice shows as paid.",
        });
    }

    [Fact]
    public async Task CreateAsync_PartialAmount_IsAccepted()
    {
        var odoo = Odoo(Move());

        await Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 400m, "Bank TND"), CancellationToken.None);

        Created(odoo).GetProperty("amount").GetDecimal().Should().Be(400m);
    }

    [Fact]
    public async Task CreateAsync_MoreThanDue_IsRefusedAndNothingCreated()
    {
        var odoo = Odoo(Move());

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 1190.001m, "Bank TND"), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("1190.001 is more than the 1190.000 TND still due on INV-2026-00012");

        WasCreated(odoo).Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task CreateAsync_AmountNotPositive_IsRefused(int amount)
    {
        var odoo = Odoo(Move());

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", amount, "Bank TND"), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("The amount must be greater than 0");

        odoo.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("draft", "not_paid", "Only posted invoices and bills can be paid; INV-2026-00012 is draft")]
    [InlineData("cancel", "not_paid", "Only posted invoices and bills can be paid; INV-2026-00012 is cancel")]
    [InlineData("posted", "paid", "INV-2026-00012 is already paid")]
    [InlineData("posted", "in_payment", "INV-2026-00012 is already paid")]
    public async Task CreateAsync_NotPayable_IsRefusedAndNothingCreated(string state, string paymentState, string message)
    {
        var odoo = Odoo(Move(state: state, paymentState: paymentState));

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 100m, "Bank TND"), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage(message);

        WasCreated(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_UnknownDocument_IsRefused()
    {
        var act = () => Service(Odoo("[]")).CreateAsync(new DraftPaymentRequest("INV-2026-09999", 100m, "Bank TND"), CancellationToken.None);

        await act.Should().ThrowAsync<McpException>().WithMessage("No invoice, bill or refund 'INV-2026-09999'");
    }

    [Fact]
    public async Task CreateAsync_UnknownJournal_IsRefusedListingTheBankAndCashJournals()
    {
        var odoo = Odoo(Move());

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 100m, "Sales"), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("No bank or cash journal 'Sales' (available: Bank TND (TN5900000000000000000001), Bank EUR (TN5900000000000000000002), Caisse)");

        WasCreated(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_JournalByIban_IsFound()
    {
        var odoo = Odoo(Move());

        await Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 100m, "TN5900000000000000000001"), CancellationToken.None);

        Created(odoo).GetProperty("journal_id").GetInt32().Should().Be(6);
    }

    [Fact]
    public async Task CreateAsync_JournalCurrencyDiffersFromTheInvoices_IsRefused()
    {
        var odoo = Odoo(Move());

        await FluentActions.Awaiting(() => Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 100m, "Bank EUR"), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Journal Bank EUR is in EUR but INV-2026-00012 is in TND; use a TND journal");

        WasCreated(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_EuroInvoiceOnTheEuroJournal_IsAccepted()
    {
        var odoo = Odoo(Move(currency: 126, currencyName: "EUR", residual: 1200m));

        await Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 1200m, "Bank EUR"), CancellationToken.None);

        Created(odoo).GetProperty("journal_id").GetInt32().Should().Be(7);
    }

    [Fact]
    public async Task CreateAsync_Success_NotesItInThePaymentsChatter()
    {
        var odoo = Odoo(Move());

        await Service(odoo).CreateAsync(new DraftPaymentRequest("INV-2026-00012", 100m, "Bank TND"), CancellationToken.None);

        odoo.Requests.Should().Contain(r => r.Uri.AbsolutePath == "/json/2/account.payment/message_post");
    }
}
