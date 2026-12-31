using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthology.Modules.Tracking;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Anthology.Tests;

public sealed class ListDescriptionImportTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    private const string PublicUrl = "https://93.184.216.34/description.txt";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private WebApplicationFactory<Program> CreateFactory(
        HttpMessageHandler handler,
        TimeSpan? timeout = null
    ) =>
        fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services
                    .AddHttpClient(ImportListDescription.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
                if (timeout is not null)
                    services
                        .AddHttpClient(ImportListDescription.HttpClientName)
                        .ConfigureHttpClient(client => client.Timeout = timeout.Value);
            })
        );

    private WebApplicationFactory<Program> CreateFactoryWithDns(IDnsResolver dnsResolver) =>
        fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDnsResolver>();
                services.AddSingleton(dnsResolver);
            })
        );

    private static StubHttpHandler RespondWith(string text) =>
        new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(text, Encoding.UTF8, "text/plain"),
        });

    private static string BuildUrl(string address)
    {
        var host = address.Contains(':') ? $"[{address}]" : address;
        return $"http://{host}/description.txt";
    }

    private static async Task<CuratedListDto> CreateListAsync(
        HttpClient client,
        string? description,
        CancellationToken ct
    )
    {
        var response = await client.PostAsJsonAsync(
            "/api/tracking/lists",
            new
            {
                Name = "Imported List",
                Description = description,
                Visibility = "Private",
            },
            ct
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var created = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        created.Should().NotBeNull();
        return created!;
    }

    private static Task<HttpResponseMessage> ImportAsync(
        HttpClient client,
        Guid listId,
        string? url,
        CancellationToken ct
    ) =>
        client.PostAsJsonAsync(
            $"/api/tracking/lists/{listId}/description/import",
            new { Url = url },
            ct
        );

    private static async Task<GetList.ListDetailDto> GetListAsync(
        HttpClient client,
        Guid listId,
        CancellationToken ct
    )
    {
        var response = await client.GetAsync($"/api/tracking/lists/{listId}", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<GetList.ListDetailDto>(
            JsonOptions,
            ct
        );
        detail.Should().NotBeNull();
        return detail!;
    }

    private static async Task<string> ReadProblemDetailAsync(
        HttpResponseMessage response,
        CancellationToken ct
    )
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("detail", out var detail).Should().BeTrue();
        return detail.GetString() ?? string.Empty;
    }

    [Fact]
    public async Task Import_description_returns_ok_and_list_dto()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith("A great list"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, null, ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        updated.Should().NotBeNull();
        updated!.ListId.Should().Be(list.ListId);
        updated.Name.Should().Be("Imported List");
    }

    [Fact]
    public async Task Import_description_response_holds_new_description()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith("A great list"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, null, ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        updated.Should().NotBeNull();
        updated!.Description.Should().Be("A great list");
    }

    [Fact]
    public async Task Imported_description_is_stored_on_the_list()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith("Stored from the web page"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, null, ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Stored from the web page");
    }

    [Fact]
    public async Task Imported_description_is_trimmed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith("  \n\t Imported text \r\n "));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, null, ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        updated!.Description.Should().Be("Imported text");

        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Imported text");
    }

    [Fact]
    public async Task Import_replaces_existing_description()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith("  Replacement description  "));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Original description", ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        updated!.Description.Should().Be("Replacement description");

        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Replacement description");
    }

    [Fact]
    public async Task Import_when_url_returns_error_status_returns_422_problem_details()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(
            new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))
        );
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, null, ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var detail = await ReadProblemDetailAsync(response, ct);
        detail.Should().NotBeNullOrWhiteSpace();
        detail.Should().ContainEquivalentOf("could not read the text");
    }

    [Fact]
    public async Task Import_when_url_cannot_be_reached_returns_422_problem_details()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(
            new StubHttpHandler(_ => throw new HttpRequestException("Connection refused"))
        );
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, null, ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var detail = await ReadProblemDetailAsync(response, ct);
        detail.Should().NotBeNullOrWhiteSpace();
        detail.Should().ContainEquivalentOf("could not read the text");
    }

    [Fact]
    public async Task Import_failure_keeps_previous_description()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(
            new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))
        );
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Keep this description", ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Keep this description");
    }

    [Fact]
    public async Task Unauthenticated_import_returns_401()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith("Should not be read"));
        using var client = factory.CreateClient();

        var response = await ImportAsync(client, Guid.NewGuid(), PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Import_into_another_users_list_returns_404_and_leaves_description()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith("Another user's text"));
        var owner = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var other = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(owner, "Owner's description", ct);

        var response = await ImportAsync(other, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var detail = await GetListAsync(owner, list.ListId, ct);
        detail.Description.Should().Be("Owner's description");
    }

    [Fact]
    public async Task Import_rejects_missing_or_empty_url_with_400()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = RespondWith("Should not be read");
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var missing = await ImportAsync(client, list.ListId, null, ct);
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var empty = await ImportAsync(client, list.ListId, string.Empty, ct);
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var omitted = await client.PostAsJsonAsync(
            $"/api/tracking/lists/{list.ListId}/description/import",
            new { },
            ct
        );
        omitted.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        handler.RequestCount.Should().Be(0);
        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Import_rejects_missing_body_with_400()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = RespondWith("Should not be read");
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var response = await client.PostAsync(
            $"/api/tracking/lists/{list.ListId}/description/import",
            null,
            ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        handler.RequestCount.Should().Be(0);
        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Import_rejects_non_absolute_url_with_422_and_unreadable_text_detail()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = RespondWith("Should not be read");
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var response = await ImportAsync(client, list.ListId, "not a url", ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var detail = await ReadProblemDetailAsync(response, ct);
        detail.Should().ContainEquivalentOf("could not read the text at the url");
        handler.RequestCount.Should().Be(0);
        var listDetail = await GetListAsync(client, list.ListId, ct);
        listDetail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Import_rejects_text_containing_nul_character_with_422()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = RespondWith("Before\0after");
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var detail = await ReadProblemDetailAsync(response, ct);
        detail.Should().ContainEquivalentOf("could not read the text at the url");
        handler.RequestCount.Should().Be(1);
        var listDetail = await GetListAsync(client, list.ListId, ct);
        listDetail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Import_rejects_non_http_scheme_with_422()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith("Should not be read"));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var response = await ImportAsync(client, list.ListId, "ftp://93.184.216.34/file.txt", ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Import_rejects_description_longer_than_1000_characters_with_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith(new string('a', 1001)));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Import_rejects_loopback_and_private_urls_without_fetching()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = RespondWith("Internal secret");
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var loopback = await ImportAsync(client, list.ListId, "http://127.0.0.1:8080/internal", ct);
        loopback.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        var metadata = await ImportAsync(
            client,
            list.ListId,
            "http://169.254.169.254/latest/meta-data/",
            ct
        );
        metadata.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        var privateNetwork = await ImportAsync(client, list.ListId, "http://10.0.0.5/internal", ct);
        privateNetwork.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        handler.RequestCount.Should().Be(0);
        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Unchanged");
    }

    [Theory]
    [InlineData("192.0.2.1")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    [InlineData("192.88.99.1")]
    [InlineData("2001:db8::1")]
    [InlineData("3fff::1")]
    [InlineData("2001:2::1")]
    [InlineData("2001:10::1")]
    [InlineData("2001:20::1")]
    [InlineData("100::1")]
    public async Task Import_rejects_reserved_address_without_fetching(string address)
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = RespondWith("Reserved secret");
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var response = await ImportAsync(client, list.ListId, BuildUrl(address), ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var detail = await ReadProblemDetailAsync(response, ct);
        detail.Should().ContainEquivalentOf("could not read the text at the url");
        handler.RequestCount.Should().Be(0);
        var listDetail = await GetListAsync(client, list.ListId, ct);
        listDetail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Import_rejects_private_host_and_unresolvable_host_before_request()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactoryWithDns(
            new StubDnsResolver(host =>
                host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                    ? [IPAddress.Loopback]
                    : throw new SocketException((int)SocketError.HostNotFound)
            )
        );
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var privateHost = await ImportAsync(
            client,
            list.ListId,
            "http://localhost:9/description.txt",
            ct
        );
        privateHost.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var privateDetail = await ReadProblemDetailAsync(privateHost, ct);
        privateDetail.Should().ContainEquivalentOf("could not read the text at the url");

        var unresolvable = await ImportAsync(
            client,
            list.ListId,
            "http://does-not-resolve.invalid/description.txt",
            ct
        );
        unresolvable.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var unresolvableDetail = await ReadProblemDetailAsync(unresolvable, ct);
        unresolvableDetail.Should().ContainEquivalentOf("could not read the text at the url");

        var listDetail = await GetListAsync(client, list.ListId, ct);
        listDetail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Real_connection_refuses_host_that_resolves_to_private_address()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactoryWithDns(
            new StubDnsResolver(_ => new[] { IPAddress.Loopback })
        );
        var httpClientFactory = factory.Services.GetRequiredService<IHttpClientFactory>();
        using var client = httpClientFactory.CreateClient(ImportListDescription.HttpClientName);

        var act = () => client.GetAsync("http://localhost:9/description.txt", ct);

        var exception = await act.Should().ThrowAsync<HttpRequestException>();
        exception.Which.ToString().Should().ContainEquivalentOf("non-public network address");
    }

    [Fact]
    public async Task Real_connection_refuses_host_name_that_does_not_resolve()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactoryWithDns(
            new StubDnsResolver(_ => throw new SocketException((int)SocketError.HostNotFound))
        );
        var httpClientFactory = factory.Services.GetRequiredService<IHttpClientFactory>();
        using var client = httpClientFactory.CreateClient(ImportListDescription.HttpClientName);

        var act = () => client.GetAsync("http://does-not-resolve.invalid/", ct);

        var exception = await act.Should().ThrowAsync<HttpRequestException>();
        exception.Which.Message.Should().Contain("Could not resolve the import url host.");
    }

    [Fact]
    public async Task Import_rejects_oversized_response_with_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(RespondWith(new string('a', 70_000)));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Import_follows_redirects_to_read_text()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new StubHttpHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri == "http://93.184.216.34/old")
                return new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri("https://93.184.216.34/description.txt") },
                };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("Redirected description", Encoding.UTF8, "text/plain"),
            };
        });
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, null, ct);

        var response = await ImportAsync(client, list.ListId, "http://93.184.216.34/old", ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        updated!.Description.Should().Be("Redirected description");
        handler.RequestCount.Should().Be(2);
    }

    [Fact]
    public async Task Import_rejects_redirect_to_non_public_address()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new StubHttpHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri == "http://93.184.216.34/redirect")
                return new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri("http://127.0.0.1/secret") },
                };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("Internal secret", Encoding.UTF8, "text/plain"),
            };
        });
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var response = await ImportAsync(client, list.ListId, "http://93.184.216.34/redirect", ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        handler.RequestCount.Should().Be(1);
        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Unchanged");
    }

    [Theory]
    [InlineData("192.0.2.1")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    [InlineData("192.88.99.1")]
    [InlineData("2001:db8::1")]
    [InlineData("3fff::1")]
    [InlineData("2001:2::1")]
    [InlineData("2001:10::1")]
    [InlineData("2001:20::1")]
    [InlineData("100::1")]
    public async Task Import_rejects_redirect_to_reserved_address_without_fetching_it(
        string address
    )
    {
        var ct = TestContext.Current.CancellationToken;
        var requested = new List<Uri>();
        var handler = new StubHttpHandler(request =>
        {
            requested.Add(request.RequestUri!);
            if (request.RequestUri!.AbsoluteUri == "http://93.184.216.34/redirect")
                return new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri(BuildUrl(address)) },
                };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("Reserved secret", Encoding.UTF8, "text/plain"),
            };
        });
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var response = await ImportAsync(client, list.ListId, "http://93.184.216.34/redirect", ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var detail = await ReadProblemDetailAsync(response, ct);
        detail.Should().ContainEquivalentOf("could not read the text at the url");
        requested.Should().Equal(new Uri("http://93.184.216.34/redirect"));
        var listDetail = await GetListAsync(client, list.ListId, ct);
        listDetail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Import_decodes_legacy_charset_from_content_type()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = new ByteArrayContent([0x63, 0x61, 0x66, 0xE9]);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain")
        {
            CharSet = "windows-1252",
        };
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content,
        });
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, null, ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        updated!.Description.Should().Be("café");
    }

    [Fact]
    public async Task Import_into_deleted_list_returns_conflict_without_fetching()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = RespondWith("Should not be read");
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);
        var deleted = await client.DeleteAsync($"/api/tracking/lists/{list.ListId}", ct);
        deleted.IsSuccessStatusCode.Should().BeTrue();

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Import_times_out_when_response_body_stalls()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream()),
        });
        using var factory = CreateFactory(handler, TimeSpan.FromMilliseconds(200));
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Import_decodes_utf16le_bom_without_charset()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = new ByteArrayContent([
            0xFF,
            0xFE,
            0x63,
            0x00,
            0x61,
            0x00,
            0x66,
            0x00,
            0xE9,
            0x00,
        ]);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content,
        });
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, null, ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        updated!.Description.Should().Be("café");
    }

    [Fact]
    public async Task Import_prefers_utf32le_bom_over_content_type_charset()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = new List<byte> { 0xFF, 0xFE, 0x00, 0x00 };
        bytes.AddRange(Encoding.UTF32.GetBytes("café"));
        var content = new ByteArrayContent(bytes.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" };
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content,
        });
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, null, ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        updated!.Description.Should().Be("café");
    }

    [Fact]
    public async Task Import_treats_malformed_redirect_location_as_unreadable()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("//[", UriKind.Relative) },
        });
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, "Unchanged", ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var detail = await GetListAsync(client, list.ListId, ct);
        detail.Description.Should().Be("Unchanged");
    }

    [Fact]
    public async Task Import_treats_unsupported_charset_as_unreadable_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = new StringContent("fallback text", Encoding.UTF8, "text/plain");
        content.Headers.ContentType!.CharSet = "utf-7";
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content,
        });
        using var factory = CreateFactory(handler);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        var list = await CreateListAsync(client, null, ct);

        var response = await ImportAsync(client, list.ListId, PublicUrl, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        updated!.Description.Should().Be("fallback text");
    }

    [Theory]
    [InlineData("64:ff9b::7f00:1", false)]
    [InlineData("::ffff:0:7f00:1", false)]
    [InlineData("2002:7f00:1::1", false)]
    [InlineData("2001:0:7f00:1::", false)]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", true)]
    public void IsPublicAddress_rejects_ipv4_embedded_ipv6_transition_addresses(
        string address,
        bool expected
    )
    {
        ImportListDescription
            .Handler.IsPublicAddress(IPAddress.Parse(address))
            .Should()
            .Be(expected);
    }

    [Theory]
    [InlineData("192.0.2.0")]
    [InlineData("192.0.2.255")]
    [InlineData("198.51.100.0")]
    [InlineData("198.51.100.255")]
    [InlineData("203.0.113.0")]
    [InlineData("203.0.113.255")]
    [InlineData("192.88.99.0")]
    [InlineData("192.88.99.255")]
    [InlineData("2001:db8::")]
    [InlineData("2001:db8:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("3fff::")]
    [InlineData("3fff:fff:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("2001:2::")]
    [InlineData("2001:2:0:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("2001:10::")]
    [InlineData("2001:1f:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("2001:20::")]
    [InlineData("2001:2f:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("100::")]
    [InlineData("100:0:0:0:ffff:ffff:ffff:ffff")]
    public void IsPublicAddress_rejects_reserved_documentation_and_transition_ranges(string address)
    {
        ImportListDescription.Handler.IsPublicAddress(IPAddress.Parse(address)).Should().BeFalse();
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override async Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        )
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class StubDnsResolver(Func<string, IPAddress[]> resolve) : IDnsResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            try
            {
                return Task.FromResult(resolve(host));
            }
            catch (Exception ex)
            {
                return Task.FromException<IPAddress[]>(ex);
            }
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            RequestCount++;
            try
            {
                return Task.FromResult(respond(request));
            }
            catch (Exception ex)
            {
                return Task.FromException<HttpResponseMessage>(ex);
            }
        }
    }
}
