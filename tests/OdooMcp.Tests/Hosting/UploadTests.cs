using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using OdooMcp.Hosting;
using OdooMcp.Odoo;
using OdooMcp.Tests.Support;

namespace OdooMcp.Tests.Hosting;

/// <summary>OMCB-02: uploading a document to the hosted server.</summary>
public sealed class UploadTests : IAsyncLifetime, IDisposable
{
    private const string _token = "test-bearer-token-0123456789abcdefghij";
    private static readonly byte[] _pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n% confidential supplier bill 4711\n%%EOF\n");
    private readonly CapturingLoggerProvider _logs = new();
    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        _app = HttpServer.Build([], TestSettings.Create(), new HttpHostSettings(_token), builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(_logs);
            builder.Services.AddHttpClient<OdooClient>().ConfigurePrimaryHttpMessageHandler(FakeOdoo.HealthyServer);
        });
        await _app.StartAsync();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    public void Dispose() => _logs.Dispose();

    private async Task<HttpResponseMessage> UploadAsync(byte[] content, string? token = _token, string fileName = "facture.pdf")
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/uploads") { Content = form };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await _app.GetTestServer().CreateClient().SendAsync(request);
    }

    [Fact]
    public async Task Upload_PdfWithToken_Returns201AndAnUploadId()
    {
        using var response = await UploadAsync(_pdf);
        var body = await response.Content.ReadFromJsonAsync<UploadResult>();

        new { response.StatusCode, HasId = !string.IsNullOrEmpty(body?.UploadId), body?.Size }.Should().BeEquivalentTo(new
        {
            StatusCode = HttpStatusCode.Created,
            HasId = true,
            Size = (long?)_pdf.Length,
        });
    }

    [Fact]
    public async Task Upload_StoredFile_CanBeTakenByItsId()
    {
        using var response = await UploadAsync(_pdf, fileName: "F-2026-118.pdf");
        var body = (await response.Content.ReadFromJsonAsync<UploadResult>())!;

        var stored = _app.Services.GetRequiredService<UploadStore>().Get(body.UploadId);

        new { stored.FileName, Content = stored.Content.ToArray() }.Should().BeEquivalentTo(new { FileName = "F-2026-118.pdf", Content = _pdf });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-token-0123456789abcdefghijklmn")]
    public async Task Upload_WithoutTheRightToken_Is401AndStoresNothing(string? token)
    {
        using var response = await UploadAsync(_pdf, token);

        new { response.StatusCode, Stored = _app.Services.GetRequiredService<UploadStore>().Count }
            .Should().BeEquivalentTo(new { StatusCode = HttpStatusCode.Unauthorized, Stored = 0 });
    }

    [Fact]
    public async Task Upload_NotAPdf_Is415()
    {
        using var response = await UploadAsync(Encoding.ASCII.GetBytes("PK\u0003\u0004 a zip, not a pdf"));

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task Upload_PdfStartingWithAByteOrderMark_IsAccepted()
    {
        using var response = await UploadAsync([0xEF, 0xBB, 0xBF, .. _pdf]);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Upload_Over10Megabytes_Is413()
    {
        var big = new byte[(10 * 1024 * 1024) + 1];
        _pdf.CopyTo(big, 0);

        using var response = await UploadAsync(big);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task Upload_NoFilePart_Is400()
    {
        using var form = new MultipartFormDataContent { { new StringContent("hello"), "note" } };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/uploads") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

        using var response = await _app.GetTestServer().CreateClient().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Upload_AnyOutcome_LogsNeitherContentNorNameNorToken()
    {
        using (await UploadAsync(_pdf, fileName: "Facture-Client-Confidentiel.pdf"))
        using (await UploadAsync(_pdf, token: "wrong-token-0123456789abcdefghijklmn"))
        {
        }

        _logs.Lines.Should().NotContain(l =>
            l.Contains("confidential supplier bill", StringComparison.Ordinal)
            || l.Contains("Confidentiel", StringComparison.Ordinal)
            || l.Contains(_token, StringComparison.Ordinal));
    }

    [Fact]
    public void Get_AfterOneHour_SaysTheUploadExpired()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero));
        var store = new UploadStore(clock);
        var id = store.Add("facture.pdf", _pdf);
        clock.Advance(TimeSpan.FromMinutes(61));

        var act = () => store.Get(id);

        act.Should().Throw<McpException>().WithMessage("Upload expired or unknown; upload the file again");
    }

    [Fact]
    public void Get_UnknownId_SaysSo()
    {
        var act = () => new UploadStore(TimeProvider.System).Get("not-an-upload");

        act.Should().Throw<McpException>().WithMessage("Upload expired or unknown; upload the file again");
    }

    [Fact]
    public void Get_WithinTheHour_ReturnsTheFile()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero));
        var store = new UploadStore(clock);
        var id = store.Add("facture.pdf", _pdf);
        clock.Advance(TimeSpan.FromMinutes(59));

        store.Get(id).FileName.Should().Be("facture.pdf");
    }

    private sealed record UploadResult(string UploadId, string FileName, long Size, DateTimeOffset ExpiresAt);

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
