using System.Net;
using System.Net.Http.Json;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Xunit;

namespace Anthology.Tests;

public sealed class LoginWithWrongPasswordTests(WebAppFixture fixture)
    : IClassFixture<WebAppFixture>
{
    [Fact]
    public async Task Login_with_wrong_password_does_not_return_ok_and_sets_no_session_cookie()
    {
        var client = fixture.Factory.CreateClient();
        var email = $"test-{Guid.NewGuid():N}@example.com";
        var password = "TestPassword123";

        var registerResponse = await client.PostAsJsonAsync(
            "/api/identity/register",
            new { Email = email, Password = password },
            TestContext.Current.CancellationToken
        );
        registerResponse.EnsureSuccessStatusCode();

        var response = await client.PostAsJsonAsync(
            "/api/identity/login",
            new { Email = email, Password = "WrongPassword123" },
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().NotBe(HttpStatusCode.OK);

        var setCookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [];
        setCookies
            .Should()
            .NotContain(cookie => cookie.StartsWith("anthology.auth=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Login_with_nul_character_in_email_returns_401_invalid_credentials()
    {
        var client = fixture.Factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/identity/login",
            new { Email = "member\0@example.test", Password = "wrongpass" },
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Should().Contain("Invalid credentials");
    }
}
