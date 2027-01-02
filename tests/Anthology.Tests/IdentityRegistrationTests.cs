using System.Net;
using System.Net.Http.Json;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Xunit;

namespace Anthology.Tests;

public sealed class IdentityRegistrationTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    [Fact]
    public async Task Registering_with_an_email_that_is_already_used_does_not_return_ok()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var email = $"test-{Guid.NewGuid():N}@example.com";
        var password = "TestPassword123";

        var firstResponse = await client.PostAsJsonAsync(
            "/api/identity/register",
            new { Email = email, Password = password },
            ct
        );
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var secondResponse = await client.PostAsJsonAsync(
            "/api/identity/register",
            new { Email = email, Password = password },
            ct
        );
        secondResponse.StatusCode.Should().NotBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Registering_with_an_email_longer_than_256_characters_returns_bad_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var email = new string('a', 300) + "@example.test";

        var response = await client.PostAsJsonAsync(
            "/api/identity/register",
            new { Email = email, Password = "Password123!" },
            ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Registering_with_a_one_letter_password_does_not_return_ok()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var email = $"test-{Guid.NewGuid():N}@example.com";

        var response = await client.PostAsJsonAsync(
            "/api/identity/register",
            new { Email = email, Password = "a" },
            ct
        );

        response.StatusCode.Should().NotBe(HttpStatusCode.OK);
    }
}
