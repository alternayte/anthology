using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthology.Modules.Catalog;
using Anthology.Modules.Tracking;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Anthology.Tests;

public sealed class ListImportCompressionTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    private const string PublicUrl = "https://93.184.216.34/titles.txt";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private WebApplicationFactory<Program> CreateFactory(HttpMessageHandler handler) =>
        fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services
                    .AddHttpClient(ImportList.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
            })
        );

    private static StubHttpHandler RespondWith(byte[] body, string contentEncoding) =>
        new(_ =>
        {
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            content.Headers.ContentEncoding.Add(contentEncoding);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

    private static byte[] CompressWith(string text, Func<Stream, Stream> createCompressor)
    {
        var data = Encoding.UTF8.GetBytes(text);
        using var output = new MemoryStream();
        using (var stream = createCompressor(output))
            stream.Write(data);
        return output.ToArray();
    }

    private static byte[] Gzip(string text) =>
        text.Length == 0
            ? Convert.FromHexString("1F8B08000000000000FF03000000000000000000")
            : CompressWith(
                text,
                output => new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true)
            );

    private static byte[] Zlib(string text) =>
        text.Length == 0
            ? Convert.FromHexString("789C030000000001")
            : CompressWith(
                text,
                output => new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)
            );

    private static byte[] RawDeflate(string text) =>
        CompressWith(
            text,
            output => new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true)
        );

    private static byte[] CorruptZlibContainingRawDeflate(string title)
    {
        var rest = Encoding.UTF8.GetBytes($"{title}\n");
        var payload = new List<byte> { 0x78, 0x01, 0x00, 0xFE, 0xFF, (byte)'\n', 0x01 };
        payload.Add((byte)(rest.Length & 0xFF));
        payload.Add((byte)((rest.Length >> 8) & 0xFF));
        payload.Add((byte)(~rest.Length & 0xFF));
        payload.Add((byte)((~rest.Length >> 8) & 0xFF));
        payload.AddRange(rest);
        return payload.ToArray();
    }

    private async Task<Guid> SeedTitleAsync(string name)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var catalogDb = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var title = new Title
        {
            TitleId = Guid.NewGuid(),
            ExternalId = $"import-compression-{Guid.NewGuid():N}",
            MediaType = MediaType.Film,
            Name = name,
            Year = 2020,
            Overview = "A title seeded for list import compression tests.",
        };
        catalogDb.Titles.Add(title);
        await catalogDb.SaveChangesAsync(TestContext.Current.CancellationToken);
        return title.TitleId;
    }

    private static async Task<HttpResponseMessage> ImportAsync(
        HttpClient client,
        string name,
        string url,
        CancellationToken ct
    ) =>
        await client.PostAsJsonAsync(
            "/api/tracking/lists/import",
            new { Name = name, Url = url },
            ct
        );

    private static async Task<GetList.ListDetailDto> GetListAsync(
        HttpClient client,
        Guid listId,
        CancellationToken ct
    )
    {
        var response = await client.GetAsync($"/api/tracking/lists/{listId}", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<GetList.ListDetailDto>(
            JsonOptions,
            ct
        );
        detail.Should().NotBeNull();
        return detail!;
    }

    private static async Task AssertFetchFailedAsync(
        HttpResponseMessage response,
        CancellationToken ct
    )
    {
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadAsStringAsync(ct);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("title", out var title).Should().BeTrue();
        title.GetString().Should().Be("lists.import_fetch_failed");
    }

    [Fact]
    public async Task Gzip_empty_file_creates_empty_list()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith(Gzip(""), "gzip"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Empty Gzip List", PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);
        result.Should().NotBeNull();
        result!.AddedCount.Should().Be(0);
        result.UnmatchedLines.Should().BeEmpty();
        var detail = await GetListAsync(client, result.ListId, ct);
        detail.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Deflate_empty_file_creates_empty_list()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith(Zlib(""), "deflate"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Empty Deflate List", PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);
        result.Should().NotBeNull();
        result!.AddedCount.Should().Be(0);
        result.UnmatchedLines.Should().BeEmpty();
        var detail = await GetListAsync(client, result.ListId, ct);
        detail.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Gzip_with_extra_bytes_after_compressed_data_returns_fetch_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        var titleName = $"Gzip Extra {Guid.NewGuid():N}";
        await SeedTitleAsync(titleName);
        var body = Gzip($"{titleName}\n").Concat(new byte[] { 0x00, 0x01 }).ToArray();
        using var factory = CreateFactory(RespondWith(body, "gzip"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Gzip Extra List", PublicUrl, ct);

        await AssertFetchFailedAsync(response, ct);
    }

    [Fact]
    public async Task Deflate_with_extra_bytes_after_compressed_data_returns_fetch_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        var titleName = $"Deflate Extra {Guid.NewGuid():N}";
        await SeedTitleAsync(titleName);
        var body = Zlib($"{titleName}\n").Concat(new byte[] { 0x00, 0x01 }).ToArray();
        using var factory = CreateFactory(RespondWith(body, "deflate"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Deflate Extra List", PublicUrl, ct);

        await AssertFetchFailedAsync(response, ct);
    }

    [Fact]
    public async Task Concatenated_gzip_parts_are_read_in_full()
    {
        var ct = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N");
        var titleA = $"Gzip Part A {suffix}";
        var titleB = $"Gzip Part B {suffix}";
        await SeedTitleAsync(titleA);
        await SeedTitleAsync(titleB);
        var body = Gzip($"{titleA}\n").Concat(Gzip($"{titleB}\n")).ToArray();
        using var factory = CreateFactory(RespondWith(body, "gzip"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Concatenated Gzip List", PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);
        result.Should().NotBeNull();
        result!.AddedCount.Should().Be(2);
        var detail = await GetListAsync(client, result.ListId, ct);
        detail.Items.Select(i => i.Title).Should().Equal(titleA, titleB);
    }

    [Fact]
    public async Task Corrupt_deflate_with_valid_zlib_header_returns_fetch_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        var titleName = $"Zlib Corrupt {Guid.NewGuid():N}";
        await SeedTitleAsync(titleName);
        var body = CorruptZlibContainingRawDeflate(titleName);
        using var factory = CreateFactory(RespondWith(body, "deflate"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Corrupt Zlib List", PublicUrl, ct);

        await AssertFetchFailedAsync(response, ct);
    }

    [Fact]
    public async Task Empty_gzip_body_returns_fetch_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith([], "gzip"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Empty Gzip Body List", PublicUrl, ct);

        await AssertFetchFailedAsync(response, ct);
    }

    [Fact]
    public async Task Empty_deflate_body_returns_fetch_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith([], "deflate"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Empty Deflate Body List", PublicUrl, ct);

        await AssertFetchFailedAsync(response, ct);
    }

    [Fact]
    public async Task Truncated_gzip_returns_fetch_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = Gzip("Truncated Gzip Title\n");
        using var factory = CreateFactory(RespondWith(body[..^1], "gzip"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Truncated Gzip List", PublicUrl, ct);

        await AssertFetchFailedAsync(response, ct);
    }

    [Fact]
    public async Task Gzip_cut_off_directly_after_header_returns_fetch_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = Gzip("Header Only Gzip Title\n");
        using var factory = CreateFactory(RespondWith(body[..10], "gzip"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Gzip Header Only List", PublicUrl, ct);

        await AssertFetchFailedAsync(response, ct);
    }

    [Fact]
    public async Task Truncated_deflate_returns_fetch_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = Zlib("Truncated Deflate Title\n");
        using var factory = CreateFactory(RespondWith(body[..^1], "deflate"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Truncated Deflate List", PublicUrl, ct);

        await AssertFetchFailedAsync(response, ct);
    }

    [Fact]
    public async Task Deflate_cut_off_directly_after_zlib_header_returns_fetch_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = Zlib("Header Only Deflate Title\n");
        using var factory = CreateFactory(RespondWith(body[..2], "deflate"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Deflate Header Only List", PublicUrl, ct);

        await AssertFetchFailedAsync(response, ct);
    }

    [Fact]
    public async Task Raw_deflate_without_zlib_header_imports_titles()
    {
        var ct = TestContext.Current.CancellationToken;
        var titleName = $"Raw Deflate {Guid.NewGuid():N}";
        var titleId = await SeedTitleAsync(titleName);
        var body = RawDeflate($"{titleName}\n");
        using var factory = CreateFactory(RespondWith(body, "deflate"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);

        using var response = await ImportAsync(client, "Raw Deflate List", PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);
        result.Should().NotBeNull();
        result!.AddedCount.Should().Be(1);
        var detail = await GetListAsync(client, result.ListId, ct);
        detail.Items.Should().ContainSingle(i => i.TitleId == titleId);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(respond(request));
    }
}
