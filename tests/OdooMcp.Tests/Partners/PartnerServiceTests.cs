using System.Text.Json;
using OdooMcp.Partners;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Partners;

/// <summary>OMCP-03: find and read partners.</summary>
public sealed class PartnerServiceTests
{
    private const string _alpha = """
        {"id": 12, "name": "Société _alpha SARL", "vat": "1234567J", "email": "contact@alpha.example", "phone": "+216 71 000 000",
         "city": "Tunis", "country_id": [224, "Tunisia"], "parent_id": false, "is_company": true, "customer_rank": 3, "supplier_rank": 0}
        """;

    private static (PartnerService Service, StubHttpHandler Odoo) Create(string searchRead, int count) =>
        Create(new Dictionary<string, string>
        {
            ["/json/2/res.partner/search_read"] = searchRead,
            ["/json/2/res.partner/search_count"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

    private static (PartnerService Service, StubHttpHandler Odoo) Create(IReadOnlyDictionary<string, string> routes)
    {
        var odoo = StubHttpHandler.Routes(routes);
        return (new PartnerService(TestOdoo.Client(odoo)), odoo);
    }

    private static JsonElement SearchReadBody(StubHttpHandler odoo) =>
        JsonDocument.Parse(odoo.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/search_read", StringComparison.Ordinal)).Body!).RootElement;

    [Fact]
    public async Task SearchAsync_ByName_ReturnsThePartnerWithItsDetails()
    {
        var (service, _) = Create($"[{_alpha}]", 1);

        var result = await service.SearchAsync("alpha", CancellationToken.None);

        result.Partners.Should().ContainSingle().Which.Should().Be(new PartnerSummary(
            Id: 12,
            Name: "Société _alpha SARL",
            MatriculeFiscale: "1234567J",
            Email: "contact@alpha.example",
            Phone: "+216 71 000 000",
            City: "Tunis",
            Country: "Tunisia",
            ParentCompany: null,
            IsCompany: true,
            IsCustomer: true,
            IsSupplier: false));
    }

    [Fact]
    public async Task SearchAsync_ByName_SearchesNameEmailAndReference()
    {
        var (service, odoo) = Create("[]", 0);

        await service.SearchAsync("alpha", CancellationToken.None);

        SearchReadBody(odoo).GetProperty("domain").GetRawText().Should()
            .Be("""["|","|",["name","ilike","alpha"],["email","ilike","alpha"],["ref","ilike","alpha"]]""");
    }

    [Fact]
    public async Task SearchAsync_AsksForAtMostFiftyRecords()
    {
        var (service, odoo) = Create("[]", 0);

        await service.SearchAsync("alpha", CancellationToken.None);

        SearchReadBody(odoo).GetProperty("limit").GetInt32().Should().Be(50);
    }

    [Fact]
    public async Task SearchAsync_ByMatriculeWithSlashes_FindsThePartnerStoredWithout()
    {
        const string candidates = """
            [{"id": 20, "name": "Gamma", "vat": "1234567AM000", "email": false, "phone": false, "city": false,
              "country_id": false, "parent_id": false, "is_company": true, "customer_rank": 1, "supplier_rank": 0},
             {"id": 21, "name": "Gamma bis", "vat": "1234567/B/M/000", "email": false, "phone": false, "city": false,
              "country_id": false, "parent_id": false, "is_company": true, "customer_rank": 0, "supplier_rank": 1}]
            """;
        var (service, _) = Create(candidates, 2);

        var result = await service.SearchAsync("1234567/A/M/000", CancellationToken.None);

        result.Partners.Select(p => p.Id).Should().Equal(20);
    }

    [Fact]
    public async Task SearchAsync_ByMatricule_NarrowsOdooSearchToItsDigits()
    {
        var (service, odoo) = Create("[]", 0);

        await service.SearchAsync("1234567/A/M/000", CancellationToken.None);

        SearchReadBody(odoo).GetProperty("domain").GetRawText().Should().Be("""[["vat","ilike","1234567"]]""");
    }

    [Fact]
    public async Task SearchAsync_ByMatricule_StoredWithSlashes_IsFound()
    {
        const string stored = """
            [{"id": 21, "name": "Gamma bis", "vat": "1234567/b/m/000", "email": false, "phone": false, "city": false,
              "country_id": false, "parent_id": false, "is_company": true, "customer_rank": 0, "supplier_rank": 1}]
            """;
        var (service, _) = Create(stored, 1);

        var result = await service.SearchAsync("1234567BM000", CancellationToken.None);

        result.Partners.Select(p => p.Id).Should().Equal(21);
    }

    [Fact]
    public async Task SearchAsync_NoMatch_ReturnsEmptyWithMessage()
    {
        var (service, _) = Create("[]", 0);

        var result = await service.SearchAsync("xyz", CancellationToken.None);

        new { result.Partners.Count, result.Message }.Should().BeEquivalentTo(new { Count = 0, Message = "No partner matches 'xyz'" });
    }

    [Fact]
    public async Task SearchAsync_TwoHundredMatches_ReturnsFiftyWithTheTotalAndATruncationNote()
    {
        var fifty = "[" + string.Join(",", Enumerable.Repeat(_alpha, 50)) + "]";
        var (service, _) = Create(fifty, 200);

        var result = await service.SearchAsync("a", CancellationToken.None);

        new { result.Partners.Count, result.Total, result.Truncated, result.Message }.Should().BeEquivalentTo(new
        {
            Count = 50,
            Total = 200,
            Truncated = true,
            Message = "Showing 50 of 200 partners matching 'a'; refine the search to see the others",
        });
    }

    [Fact]
    public async Task SearchAsync_FewMatches_IsNotTruncatedAndHasNoMessage()
    {
        var (service, _) = Create($"[{_alpha}]", 1);

        var result = await service.SearchAsync("alpha", CancellationToken.None);

        new { result.Total, result.Truncated, result.Message }.Should().BeEquivalentTo(new { Total = 1, Truncated = false, Message = (string?)null });
    }

    [Fact]
    public async Task SearchAsync_ContactOfACompany_ReportsTheCompanyAndEmptyFieldsAsNull()
    {
        const string contact = """
            [{"id": 30, "name": "Jane Doe", "vat": false, "email": false, "phone": false, "city": false,
              "country_id": false, "parent_id": [12, "Société _alpha SARL"], "is_company": false, "customer_rank": 0, "supplier_rank": 0}]
            """;
        var (service, _) = Create(contact, 1);

        var result = await service.SearchAsync("jane", CancellationToken.None);

        result.Partners.Single().Should().BeEquivalentTo(new { ParentCompany = "Société _alpha SARL", MatriculeFiscale = (string?)null, Email = (string?)null });
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SearchAsync_BlankQuery_IsRejected(string query)
    {
        var (service, odoo) = Create("[]", 0);

        var act = () => service.SearchAsync(query, CancellationToken.None);

        (await act.Should().ThrowAsync<ModelContextProtocol.McpException>()).Which.Message.Should()
            .Be("Give a name, email, reference or matricule fiscale to search for");
    }
}
