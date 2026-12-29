using System.Net;
using System.Net.Http.Json;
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

    [Fact]
    public async Task Register_with_email_and_no_password_returns_400()
    {
        var client = fixture.Factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/identity/register",
            new { Email = $"test-{Guid.NewGuid():N}@example.com" },
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Register_with_password_and_no_email_returns_400()
    {
        var client = fixture.Factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/identity/register",
            new { Password = "TestPassword123" },
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
