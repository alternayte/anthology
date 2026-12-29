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
    public async Task Logout_succeeds_and_returns_me_to_unauthenticated()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await AuthHelper.CreateAuthenticatedClientAsync(fixture.Factory, ct);

        var meBefore = await client.GetAsync("/api/identity/me", ct);
        meBefore.StatusCode.Should().Be(HttpStatusCode.OK);

        var logout = await client.PostAsync("/api/identity/logout", null, ct);
        logout.StatusCode.Should().Be(HttpStatusCode.OK);

        var meAfter = await client.GetAsync("/api/identity/me", ct);
        meAfter.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var body = await meAfter.Content.ReadFromJsonAsync<JsonElement>(ct);
        body.GetProperty("authenticated").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Me_after_logout_answers_like_anonymous_visitor()
    {
        var ct = TestContext.Current.CancellationToken;
        var anonymous = fixture.Factory.CreateClient();

        var anonymousResponse = await anonymous.GetAsync("/api/identity/me", ct);
        var anonymousBody = await anonymousResponse.Content.ReadAsStringAsync(ct);

        var client = await AuthHelper.CreateAuthenticatedClientAsync(fixture.Factory, ct);
        var logout = await client.PostAsync("/api/identity/logout", null, ct);
        logout.StatusCode.Should().Be(HttpStatusCode.OK);

        var afterResponse = await client.GetAsync("/api/identity/me", ct);
        afterResponse.StatusCode.Should().Be(anonymousResponse.StatusCode);
        afterResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var afterBody = await afterResponse.Content.ReadAsStringAsync(ct);
        afterBody.Should().Be(anonymousBody);
    }
}
