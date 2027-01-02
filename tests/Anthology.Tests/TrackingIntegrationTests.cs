using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Anthology.Modules.Catalog;
using Anthology.Modules.Tracking;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Anthology.Tests;

public sealed class TrackingIntegrationTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    [Fact]
    public async Task Unauthenticated_tracking_request_returns_401()
    {
        var client = fixture.Factory.CreateClient();
        var response = await client.PostAsJsonAsync(
            $"/api/tracking/items/{Guid.NewGuid()}/want",
            new { },
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Identity_me_unauthenticated_returns_401()
    {
        var client = fixture.Factory.CreateClient();
        var response = await client.GetAsync(
            "/api/identity/me",
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private Task<HttpClient> CreateAuthenticatedClientAsync() =>
        AuthHelper.CreateAuthenticatedClientAsync(
            fixture.Factory,
            TestContext.Current.CancellationToken
        );

    private async Task<Guid> SeedTitleAsync()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var catalogDb = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var title = new Title
        {
            TitleId = Guid.NewGuid(),
            ExternalId = $"tmdb-{Guid.NewGuid():N}",
            MediaType = MediaType.Film,
            Name = "The Matrix",
            Year = 1999,
            PosterPath = "/poster.jpg",
            Overview = "A computer hacker learns about the true nature of reality.",
        };
        catalogDb.Titles.Add(title);
        await catalogDb.SaveChangesAsync(TestContext.Current.CancellationToken);
        return title.TitleId;
    }

    [Fact]
    public async Task Want_item_persists_library_projection()
    {
        var client = await CreateAuthenticatedClientAsync();
        var titleId = await SeedTitleAsync();

        var response = await client.PostAsJsonAsync(
            $"/api/tracking/items/{titleId}/want",
            new { },
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = fixture.Factory.Services.CreateScope();
        var trackingDb = scope.ServiceProvider.GetRequiredService<TrackingDbContext>();
        var libraryItem = await trackingDb
            .LibraryItems.AsNoTracking()
            .FirstOrDefaultAsync(i => i.TitleId == titleId, TestContext.Current.CancellationToken);

        libraryItem.Should().NotBeNull();
        libraryItem!.Title.Should().Be("The Matrix");
        libraryItem.MediaType.Should().Be(MediaType.Film);
        libraryItem.Status.Should().Be(TrackedStatus.WantToConsume);
    }

    [Fact]
    public async Task Want_item_persists_diary_projection()
    {
        var client = await CreateAuthenticatedClientAsync();
        var titleId = await SeedTitleAsync();

        await client.PostAsJsonAsync(
            $"/api/tracking/items/{titleId}/want",
            new { },
            TestContext.Current.CancellationToken
        );

        using var scope = fixture.Factory.Services.CreateScope();
        var trackingDb = scope.ServiceProvider.GetRequiredService<TrackingDbContext>();
        var diaryEntry = await trackingDb
            .DiaryEntries.AsNoTracking()
            .FirstOrDefaultAsync(e => e.TitleId == titleId, TestContext.Current.CancellationToken);

        diaryEntry.Should().NotBeNull();
        diaryEntry!.Status.Should().Be(TrackedStatus.WantToConsume);
    }

    [Fact]
    public async Task Diary_non_numeric_size_falls_back_to_default()
    {
        var client = await CreateAuthenticatedClientAsync();

        var response = await client.GetAsync(
            "/api/tracking/diary?size=abc",
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken
        );
        body.TryGetProperty("items", out var items).Should().BeTrue();
        items.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [Fact]
    public async Task Diary_numeric_size_returns_ok()
    {
        var client = await CreateAuthenticatedClientAsync();

        var response = await client.GetAsync(
            "/api/tracking/diary?size=2",
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken
        );
        body.TryGetProperty("items", out var items).Should().BeTrue();
        items.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [Fact]
    public async Task Want_nonexistent_title_returns_404()
    {
        var client = await CreateAuthenticatedClientAsync();

        var response = await client.PostAsJsonAsync(
            $"/api/tracking/items/{Guid.NewGuid()}/want",
            new { },
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Library_with_malformed_added_cursor_returns_ok()
    {
        var client = await CreateAuthenticatedClientAsync();

        var response = await client.GetAsync(
            "/api/tracking/library?sort=added&cursor=YWJjfDExMTExMTExLTExMTEtMTExMS0xMTExLTExMTExMTExMTExMQ%3D%3D",
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("added", "abc")]
    [InlineData("finished", "abc")]
    [InlineData("rating", "abc")]
    public async Task Library_with_unparseable_cursor_is_ignored(string sort, string value)
    {
        var client = await CreateAuthenticatedClientAsync();
        var titleId = await SeedTitleAsync();
        await client.PostAsJsonAsync(
            $"/api/tracking/items/{titleId}/want",
            new { },
            TestContext.Current.CancellationToken
        );

        var cursor = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes($"{value}|{Guid.NewGuid()}")
        );
        var response = await client.GetAsync(
            $"/api/tracking/library?sort={sort}&cursor={Uri.EscapeDataString(cursor)}",
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken
        );
        var items = body.GetProperty("items");
        items.GetArrayLength().Should().Be(1);
        items[0].GetProperty("titleId").GetGuid().Should().Be(titleId);
    }

    [Fact]
    public async Task Rate_item_with_non_numeric_rating_returns_400()
    {
        var client = await CreateAuthenticatedClientAsync();

        var response = await client.PostAsync(
            $"/api/tracking/items/{Guid.NewGuid()}/rate",
            new StringContent(
                "{\"rating\":\"abc\"}",
                System.Text.Encoding.UTF8,
                "application/json"
            ),
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Rate_item_with_missing_body_returns_400()
    {
        var client = await CreateAuthenticatedClientAsync();

        var response = await client.PostAsync(
            $"/api/tracking/items/{Guid.NewGuid()}/rate",
            null,
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
