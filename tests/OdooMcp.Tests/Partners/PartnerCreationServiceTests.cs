using System.Text.Json;
using ModelContextProtocol;
using OdooMcp.Partners;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Partners;

/// <summary>OMCP-04: create a partner.</summary>
public sealed class PartnerCreationServiceTests
{
    private const string _created = """
        [{"id": 42, "name": "Beta SA", "vat": "1234567J", "email": false, "phone": false, "city": false,
          "country_id": [224, "Tunisia"], "parent_id": false, "is_company": true, "customer_rank": 0, "supplier_rank": 0}]
        """;

    /// <summary>A stub Odoo: countries TN=224 and FR=75, no partner with any matricule unless given.</summary>
    private static (PartnerCreationService Service, StubHttpHandler Odoo) Create(string existingByVat = "[]")
    {
        var odoo = new StubHttpHandler((request, _) =>
        {
            var body = request.Body ?? string.Empty;
            var response = request.Uri.AbsolutePath switch
            {
                "/json/2/res.country/search_read" when body.Contains("\"TN\"", StringComparison.Ordinal) => """[{"id": 224}]""",
                "/json/2/res.country/search_read" when body.Contains("\"FR\"", StringComparison.Ordinal) => """[{"id": 75}]""",
                "/json/2/res.country/search_read" => "[]",
                "/json/2/res.partner/search_read" when body.Contains("\"vat\",\"ilike\"", StringComparison.Ordinal) => existingByVat,
                "/json/2/res.partner/search_read" => _created,
                "/json/2/res.partner/create" => "[42]",
                "/json/2/res.partner/message_post" => "[101]",
                _ => "null",
            };
            return Task.FromResult(StubHttpHandler.JsonResponse(System.Net.HttpStatusCode.OK, response));
        });
        var client = TestOdoo.Client(odoo);
        return (new PartnerCreationService(client, new PartnerService(client)), odoo);
    }

    private static PartnerCreation Beta(string? matricule = "1234567J", string country = "TN", string name = "Beta SA") =>
        new(name, matricule, IsCompany: true, CountryCode: country, Email: null, Phone: null, Street: null, City: null, Zip: null);

    private static JsonElement CreatedValues(StubHttpHandler odoo) =>
        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath == "/json/2/res.partner/create").Body!)
            .RootElement.GetProperty("vals_list")[0].Clone();

    private static bool Created(StubHttpHandler odoo) =>
        odoo.Requests.Any(r => r.Uri.AbsolutePath == "/json/2/res.partner/create");

    [Fact]
    public async Task CreateAsync_TunisianCompany_CreatesItWithTheMatriculeAndTunisia()
    {
        var (service, odoo) = Create();

        await service.CreateAsync(Beta(), CancellationToken.None);

        CreatedValues(odoo).GetRawText().Should().Be("""{"name":"Beta SA","is_company":true,"vat":"1234567J","country_id":224}""");
    }

    [Fact]
    public async Task CreateAsync_TunisianCompany_ReturnsTheNewPartner()
    {
        var (service, _) = Create();

        var result = await service.CreateAsync(Beta(), CancellationToken.None);

        new { result.Created, result.Partner.Id, result.Message }.Should().BeEquivalentTo(new { Created = true, Id = 42, Message = "Partner created" });
    }

    [Fact]
    public async Task CreateAsync_MatriculeInSlashedShape_IsStoredCanonical()
    {
        var (service, odoo) = Create();

        await service.CreateAsync(Beta(matricule: "1234567/a/m/000"), CancellationToken.None);

        CreatedValues(odoo).GetProperty("vat").GetString().Should().Be("1234567AM000");
    }

    [Fact]
    public async Task CreateAsync_InvalidMatricule_IsRejected()
    {
        var (service, _) = Create();

        var act = () => service.CreateAsync(Beta(matricule: "12345"), CancellationToken.None);

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should()
            .Be("Invalid matricule fiscale '12345': expected a shape like 1234567J, 1234567/A/M/000 or 1234567ABC000");
    }

    [Fact]
    public async Task CreateAsync_InvalidMatricule_CreatesNothing()
    {
        var (service, odoo) = Create();

        await FluentActions.Awaiting(() => service.CreateAsync(Beta(matricule: "12345"), CancellationToken.None)).Should().ThrowAsync<McpException>();

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_MatriculeAlreadyUsed_ReturnsTheExistingPartner()
    {
        const string existing = """
            [{"id": 7, "name": "Beta S.A.", "vat": "1234567/J", "email": false, "phone": false, "city": false,
              "country_id": [224, "Tunisia"], "parent_id": false, "is_company": true, "customer_rank": 2, "supplier_rank": 0}]
            """;
        var (service, _) = Create(existingByVat: existing);

        var result = await service.CreateAsync(Beta(), CancellationToken.None);

        new { result.Created, result.Partner.Id, result.Message }.Should().BeEquivalentTo(new { Created = false, Id = 7, Message = "Partner already exists" });
    }

    [Fact]
    public async Task CreateAsync_MatriculeAlreadyUsed_CreatesNothing()
    {
        const string existing = """
            [{"id": 7, "name": "Beta S.A.", "vat": "1234567J", "email": false, "phone": false, "city": false,
              "country_id": false, "parent_id": false, "is_company": true, "customer_rank": 0, "supplier_rank": 0}]
            """;
        var (service, odoo) = Create(existingByVat: existing);

        await service.CreateAsync(Beta(), CancellationToken.None);

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_ForeignCompanyWithoutMatricule_IsCreatedInItsCountry()
    {
        var (service, odoo) = Create();

        await service.CreateAsync(Beta(matricule: null, country: "FR", name: "Delta SAS"), CancellationToken.None);

        CreatedValues(odoo).GetRawText().Should().Be("""{"name":"Delta SAS","is_company":true,"country_id":75}""");
    }

    [Fact]
    public async Task CreateAsync_ForeignCompanyWithVatNumber_StoresItUnchecked()
    {
        var (service, odoo) = Create();

        await service.CreateAsync(Beta(matricule: "FR00123456789", country: "fr", name: "Delta SAS"), CancellationToken.None);

        CreatedValues(odoo).GetProperty("vat").GetString().Should().Be("FR00123456789");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateAsync_EmptyName_IsRejectedAndNothingIsSent(string name)
    {
        var (service, odoo) = Create();

        await FluentActions.Awaiting(() => service.CreateAsync(Beta(name: name), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("A partner name is required");

        odoo.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateAsync_UnknownCountry_IsRejectedAndNothingIsCreated()
    {
        var (service, odoo) = Create();

        await FluentActions.Awaiting(() => service.CreateAsync(Beta(matricule: null, country: "XX"), CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("Unknown country code 'XX': use the ISO 3166 two-letter code, e.g. TN or FR");

        Created(odoo).Should().BeFalse();
    }

    [Fact]
    public async Task CreateAsync_OptionalContactDetails_AreSentTrimmed()
    {
        var (service, odoo) = Create();
        var request = Beta() with { Email = " contact@beta.example ", Phone = "+216 71 000 000", City = "Sfax", Street = "Rue 1", Zip = "3000" };

        await service.CreateAsync(request, CancellationToken.None);

        CreatedValues(odoo).GetRawText().Should().Be(
            """{"name":"Beta SA","is_company":true,"vat":"1234567J","country_id":224,"email":"contact@beta.example","phone":"+216 71 000 000","street":"Rue 1","city":"Sfax","zip":"3000"}""");
    }

    [Fact]
    public async Task CreateAsync_Success_NotesTheCreationInChatter()
    {
        var (service, odoo) = Create();

        await service.CreateAsync(Beta(), CancellationToken.None);

        odoo.Requests.Should().Contain(r => r.Uri.AbsolutePath == "/json/2/res.partner/message_post");
    }
}
