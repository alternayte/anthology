using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Anthology.Modules.Catalog;
using Anthology.Modules.Identity;
using Anthology.Modules.Tracking;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Anthology.Tests;

public sealed class ListImportAmbiguousLinesTests(WebAppFixture fixture)
    : IClassFixture<WebAppFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters =
        {
            new System.Text.Json.Serialization.JsonStringEnumConverter(
                JsonNamingPolicy.SnakeCaseLower
            ),
        },
    };

    private async Task<(HttpClient Client, Guid UserId)> CreateAuthenticatedClientAsync()
    {
        var client = fixture.Factory.CreateClient();
        var email = $"test-{Guid.NewGuid():N}@example.com";
        var password = "TestPassword123";
        var ct = TestContext.Current.CancellationToken;

        await client.PostAsJsonAsync(
            "/api/identity/register",
            new { Email = email, Password = password },
            ct
        );
        var loginResponse = await client.PostAsJsonAsync(
            "/api/identity/login",
            new { Email = email, Password = password },
            ct
        );
        var auth = await loginResponse.Content.ReadFromJsonAsync<IdentityModule.AuthResponse>(
            JsonOptions,
            ct
        );
        return (client, auth!.UserId);
    }

    private async Task<Guid> SeedTitleAsync(
        string name,
        MediaType mediaType = MediaType.Film,
        Guid? parentTitleId = null
    )
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var catalogDb = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var title = new Title
        {
            TitleId = Guid.NewGuid(),
            ExternalId = $"import-{Guid.NewGuid():N}",
            MediaType = mediaType,
            Name = name,
            Year = 2020,
            Overview = "A title seeded for list import tests.",
            ParentTitleId = parentTitleId,
        };
        catalogDb.Titles.Add(title);
        await catalogDb.SaveChangesAsync(TestContext.Current.CancellationToken);
        return title.TitleId;
    }

    private async Task SeedAmbiguousTitlesAsync(string name)
    {
        await SeedTitleAsync(name, MediaType.Film);
        await SeedTitleAsync(name, MediaType.TvShow);
    }

    private static async Task<HttpResponseMessage> ImportAsync(
        HttpClient client,
        string name,
        string url
    ) =>
        await client.PostAsJsonAsync(
            "/api/tracking/lists/import",
            new { Name = name, Url = url },
            TestContext.Current.CancellationToken
        );

    private static async Task<ImportListDto> ReadImportResultAsync(
        HttpResponseMessage response,
        CancellationToken ct
    )
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);
        result.Should().NotBeNull();
        return result!;
    }

    private static async Task<GetList.ListDetailDto> GetListAsync(HttpClient client, Guid listId)
    {
        var ct = TestContext.Current.CancellationToken;
        var response = await client.GetAsync($"/api/tracking/lists/{listId}", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<GetList.ListDetailDto>(
            JsonOptions,
            ct
        );
        detail.Should().NotBeNull();
        return detail!;
    }

    [Fact]
    public async Task Import_response_includes_ambiguous_lines_list()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var titleName = $"Fargo {Guid.NewGuid():N}";
        await SeedAmbiguousTitlesAsync(titleName);
        await using var server = new TextFileServer($"{titleName}\n");

        var response = await ImportAsync(client, "Ambiguous List", server.Url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        body.TryGetProperty("ambiguousLines", out var ambiguousElement).Should().BeTrue();
        ambiguousElement.ValueKind.Should().Be(JsonValueKind.Array);
        ambiguousElement.EnumerateArray().Select(e => e.GetString()).Should().Equal(titleName);
    }

    [Fact]
    public async Task Ambiguous_line_is_reported_as_written_and_not_unmatched()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var suffix = Guid.NewGuid().ToString("N");
        var titleName = $"Fargo {suffix}";
        await SeedAmbiguousTitlesAsync(titleName);
        var writtenLine = $"fArGo {suffix}";
        await using var server = new TextFileServer($"{writtenLine}\n");

        var response = await ImportAsync(client, "Ambiguous Written Line", server.Url);

        var result = await ReadImportResultAsync(response, ct);
        result.AmbiguousLines.Should().Equal(writtenLine);
        result.UnmatchedLines.Should().BeEmpty();
    }

    [Fact]
    public async Task Ambiguous_line_adds_no_title_and_is_not_counted()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var titleName = $"Fargo {Guid.NewGuid():N}";
        await SeedAmbiguousTitlesAsync(titleName);
        await using var server = new TextFileServer($"{titleName}\n");

        var response = await ImportAsync(client, "Ambiguous Count", server.Url);

        var result = await ReadImportResultAsync(response, ct);
        result.AmbiguousLines.Should().Equal(titleName);
        result.AddedCount.Should().Be(0);
        var detail = await GetListAsync(client, result.ListId);
        detail.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Ambiguous_lines_keep_file_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var suffix = Guid.NewGuid().ToString("N");
        var nameA = $"Order Ambiguous A {suffix}";
        var nameB = $"Order Ambiguous B {suffix}";
        var uniqueName = $"Order Unique {suffix}";
        await SeedAmbiguousTitlesAsync(nameA);
        await SeedAmbiguousTitlesAsync(nameB);
        await SeedTitleAsync(uniqueName);
        await using var server = new TextFileServer($"{nameB}\n{uniqueName}\n{nameA}\n{nameB}\n");

        var response = await ImportAsync(client, "Ambiguous Order", server.Url);

        var result = await ReadImportResultAsync(response, ct);
        result.AmbiguousLines.Should().Equal(nameB, nameA, nameB);
        result.AddedCount.Should().Be(1);
    }

    [Fact]
    public async Task Ambiguous_lines_is_empty_when_no_line_matches_more_than_one_title()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var suffix = Guid.NewGuid().ToString("N");
        var titleName = $"Single Match {suffix}";
        var unknownName = $"No Match {suffix}";
        await SeedTitleAsync(titleName);
        await using var server = new TextFileServer($"{titleName}\n{unknownName}\n");

        var response = await ImportAsync(client, "No Ambiguous", server.Url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var raw = await response.Content.ReadAsStringAsync(ct);
        using var document = JsonDocument.Parse(raw);
        var body = document.RootElement;
        body.TryGetProperty("ambiguousLines", out var ambiguousElement).Should().BeTrue();
        ambiguousElement.GetArrayLength().Should().Be(0);
        var result = JsonSerializer.Deserialize<ImportListDto>(raw, JsonOptions);
        result!.AmbiguousLines.Should().BeEmpty();
    }

    [Fact]
    public async Task Unmatched_lines_do_not_include_ambiguous_lines()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var suffix = Guid.NewGuid().ToString("N");
        var ambiguousName = $"Fargo {suffix}";
        var uniqueName = $"Unique {suffix}";
        var unknownName = $"Unknown {suffix}";
        await SeedAmbiguousTitlesAsync(ambiguousName);
        await SeedTitleAsync(uniqueName);
        await using var server = new TextFileServer(
            $"{ambiguousName}\n{unknownName}\n{uniqueName}\n"
        );

        var response = await ImportAsync(client, "Ambiguous Unmatched", server.Url);

        var result = await ReadImportResultAsync(response, ct);
        result.AmbiguousLines.Should().Equal(ambiguousName);
        result.UnmatchedLines.Should().Equal(unknownName);
        result.AddedCount.Should().Be(1);
        var detail = await GetListAsync(client, result.ListId);
        detail.Items.Select(i => i.Title).Should().Equal(uniqueName);
    }

    [Fact]
    public async Task Ambiguous_match_ignores_case_in_title_name_and_line()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var suffix = Guid.NewGuid().ToString("N");
        await SeedTitleAsync($"Case Mates {suffix}", MediaType.Film);
        await SeedTitleAsync($"CASE MATES {suffix}", MediaType.TvShow);
        var line = $"case mates {suffix}";
        await using var server = new TextFileServer($"{line}\n");

        var response = await ImportAsync(client, "Ambiguous Case", server.Url);

        var result = await ReadImportResultAsync(response, ct);
        result.AmbiguousLines.Should().Equal(line);
        result.UnmatchedLines.Should().BeEmpty();
        result.AddedCount.Should().Be(0);
    }

    [Fact]
    public async Task Repeated_ambiguous_line_is_listed_once_per_occurrence()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var titleName = $"Fargo Repeat {Guid.NewGuid():N}";
        await SeedAmbiguousTitlesAsync(titleName);
        await using var server = new TextFileServer($"{titleName}\n{titleName}\n");

        var response = await ImportAsync(client, "Ambiguous Repeat", server.Url);

        var result = await ReadImportResultAsync(response, ct);
        result.AmbiguousLines.Should().Equal(titleName, titleName);
        result.UnmatchedLines.Should().BeEmpty();
    }

    [Fact]
    public async Task Kelvin_sign_and_ascii_K_titles_make_the_line_ambiguous()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var suffix = Guid.NewGuid().ToString("N");
        var asciiName = $"Kelvin {suffix}";
        var kelvinName = $"\u212Aelvin {suffix}";
        await SeedTitleAsync(asciiName, MediaType.Film);
        await SeedTitleAsync(kelvinName, MediaType.TvShow);
        var line = $"kelvin {suffix}";
        await using var server = new TextFileServer($"{line}\n");

        var response = await ImportAsync(client, "Kelvin Ambiguous", server.Url);

        var result = await ReadImportResultAsync(response, ct);
        result.AmbiguousLines.Should().Equal(line);
        result.UnmatchedLines.Should().BeEmpty();
        result.AddedCount.Should().Be(0);
        var detail = await GetListAsync(client, result.ListId);
        detail.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Single_Turkish_title_is_added_for_the_istanbul_line()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var suffix = Guid.NewGuid().ToString("N");
        var titleName = $"İstanbul {suffix}";
        var titleId = await SeedTitleAsync(titleName);
        var line = $"istanbul {suffix}";
        await using var server = new TextFileServer($"{line}\n");

        var response = await ImportAsync(client, "Turkish Title", server.Url);

        var result = await ReadImportResultAsync(response, ct);
        result.AmbiguousLines.Should().BeEmpty();
        result.UnmatchedLines.Should().BeEmpty();
        result.AddedCount.Should().Be(1);
        var detail = await GetListAsync(client, result.ListId);
        detail.Items.Should().ContainSingle(i => i.TitleId == titleId);
    }
}
