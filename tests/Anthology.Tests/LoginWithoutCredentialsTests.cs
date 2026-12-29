using System.Net;
using System.Net.Http.Json;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Xunit;

namespace Anthology.Tests;

public sealed class LoginWithoutCredentialsTests(WebAppFixture fixture)
    : IClassFixture<WebAppFixture>
{
    [Fact]
    public async Task Login_with_email_and_no_password_returns_400()
    {
        var client = fixture.Factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/identity/login",
            new { Email = "someone@example.com" },
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Login_with_empty_body_returns_400()
    {
        var client = fixture.Factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/identity/login",
            new { },
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
