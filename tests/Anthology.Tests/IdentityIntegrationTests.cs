using System.Net;
using System.Net.Http.Json;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Xunit;

namespace Anthology.Tests;

public sealed class IdentityIntegrationTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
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
