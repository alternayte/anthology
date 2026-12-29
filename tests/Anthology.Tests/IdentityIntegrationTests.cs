using System.Net;
using System.Text.Json;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Xunit;

namespace Anthology.Tests;

public sealed class IdentityIntegrationTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    [Fact]
    public async Task Me_without_cookie_does_not_return_an_account()
    {
        var client = fixture.Factory.CreateClient();

        var response = await client.GetAsync(
            "/api/identity/me",
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().NotBe(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("userId", out _).Should().BeFalse();
        document.RootElement.TryGetProperty("email", out _).Should().BeFalse();
    }
}
