using System.Net;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Xunit;

namespace Anthology.Tests;

public sealed class CatalogSearchEndpointTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    [Fact]
    public async Task Search_without_term_returns_400()
    {
        var client = fixture.Factory.CreateClient();

        var response = await client.GetAsync(
            "/api/catalog/search",
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Search_local_without_term_returns_400()
    {
        var client = fixture.Factory.CreateClient();

        var response = await client.GetAsync(
            "/api/catalog/search/local",
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
