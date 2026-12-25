using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Anthology.Modules.Catalog;
using Anthology.Modules.Identity;
using Anthology.Modules.Tracking;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Anthology.Tests;

public sealed class ListImportIntegrationTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters =
        {
            new System.Text.Json.Serialization.JsonStringEnumConverter(
                JsonNamingPolicy.SnakeCaseLower
            ),
        },
    };

    private async Task<(HttpClient Client, Guid UserId)> CreateAuthenticatedClientAsync()
    {
        var client = fixture.Factory.CreateClient();
        var email = $"test-{Guid.NewGuid():N}@example.com";
        var password = "TestPassword123";
        var ct = TestContext.Current.CancellationToken;

        await client.PostAsJsonAsync(
            "/api/identity/register",
            new { Email = email, Password = password },
            ct
        );
        var loginResponse = await client.PostAsJsonAsync(
            "/api/identity/login",
            new { Email = email, Password = password },
            ct
        );
        var auth = await loginResponse.Content.ReadFromJsonAsync<IdentityModule.AuthResponse>(
            JsonOptions,
            ct
        );
        return (client, auth!.UserId);
    }

    private async Task<Guid> SeedTitleAsync(
        string name,
        MediaType mediaType = MediaType.Film,
        Guid? parentTitleId = null
    )
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var catalogDb = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var title = new Title
        {
            TitleId = Guid.NewGuid(),
            ExternalId = $"import-{Guid.NewGuid():N}",
            MediaType = mediaType,
            Name = name,
            Year = 2020,
            Overview = "A title seeded for list import tests.",
            ParentTitleId = parentTitleId,
        };
        catalogDb.Titles.Add(title);
        await catalogDb.SaveChangesAsync(TestContext.Current.CancellationToken);
        return title.TitleId;
    }

    private static async Task<HttpResponseMessage> ImportAsync(
        HttpClient client,
        string name,
        string url
    ) =>
        await client.PostAsJsonAsync(
            "/api/tracking/lists/import",
            new { Name = name, Url = url },
            TestContext.Current.CancellationToken
        );

    private async Task<GetList.ListDetailDto> GetListAsync(HttpClient client, Guid listId)
    {
        var ct = TestContext.Current.CancellationToken;
        var response = await client.GetAsync($"/api/tracking/lists/{listId}", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<GetList.ListDetailDto>(
            JsonOptions,
            ct
        );
        detail.Should().NotBeNull();
        return detail!;
    }

    [Fact]
    public async Task Signed_in_user_can_import_list()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var titleName = $"Import Success {Guid.NewGuid():N}";
        await SeedTitleAsync(titleName);
        await using var server = new TextFileServer($"{titleName}\n");

        var response = await ImportAsync(client, "Imported List", server.Url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);
        result.Should().NotBeNull();
        result!.ListId.Should().NotBe(Guid.Empty);
        result.AddedCount.Should().Be(1);
    }

    [Fact]
    public async Task Import_reads_titles_from_file_at_url()
    {
        var (client, _) = await CreateAuthenticatedClientAsync();
        var suffix = Guid.NewGuid().ToString("N");
        var titleA = $"File A {suffix}";
        var titleB = $"File B {suffix}";
        await SeedTitleAsync(titleA);
        await SeedTitleAsync(titleB);

        await using var serverA = new TextFileServer($"{titleA}\n");
        await using var serverB = new TextFileServer($"{titleB}\n");

        var responseA = await ImportAsync(client, "List A", serverA.Url);
        responseA.StatusCode.Should().Be(HttpStatusCode.OK);
        var resultA = await responseA.Content.ReadFromJsonAsync<ImportListDto>(
            JsonOptions,
            TestContext.Current.CancellationToken
        );
        var listA = await GetListAsync(client, resultA!.ListId);
        listA.Items.Select(i => i.Title).Should().Equal(titleA);

        var responseB = await ImportAsync(client, "List B", serverB.Url);
        responseB.StatusCode.Should().Be(HttpStatusCode.OK);
        var resultB = await responseB.Content.ReadFromJsonAsync<ImportListDto>(
            JsonOptions,
            TestContext.Current.CancellationToken
        );
        var listB = await GetListAsync(client, resultB!.ListId);
        listB.Items.Select(i => i.Title).Should().Equal(titleB);
    }

    [Fact]
    public async Task Import_adds_one_item_per_matching_line()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var suffix = Guid.NewGuid().ToString("N");
        var titleA = $"First Line {suffix}";
        var titleB = $"Second Line {suffix}";
        await SeedTitleAsync(titleA);
        await SeedTitleAsync(titleB);
        await using var server = new TextFileServer($"{titleA}\n{titleB}\n");

        var response = await ImportAsync(client, "Multi Line", server.Url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);
        result!.AddedCount.Should().Be(2);
        var detail = await GetListAsync(client, result.ListId);
        detail.Items.Select(i => i.Title).Should().BeEquivalentTo([titleA, titleB]);
    }

    [Fact]
    public async Task Import_matches_titles_ignoring_case()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var titleName = $"Case Sensitive Name {Guid.NewGuid():N}";
        var titleId = await SeedTitleAsync(titleName);
        await using var server = new TextFileServer($"{titleName.ToUpperInvariant()}\n");

        var response = await ImportAsync(client, "Case Test", server.Url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);
        result!.AddedCount.Should().Be(1);
        result.UnmatchedLines.Should().BeEmpty();
        var detail = await GetListAsync(client, result.ListId);
        detail.Items.Should().ContainSingle(i => i.TitleId == titleId);
    }

    [Fact]
    public async Task Import_preserves_file_line_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var suffix = Guid.NewGuid().ToString("N");
        var titleA = $"Order A {suffix}";
        var titleB = $"Order B {suffix}";
        var titleC = $"Order C {suffix}";
        var idA = await SeedTitleAsync(titleA);
        var idB = await SeedTitleAsync(titleB);
        var idC = await SeedTitleAsync(titleC);
        await using var server = new TextFileServer($"{titleB}\n{titleA}\n{titleC}\n");

        var response = await ImportAsync(client, "Ordered List", server.Url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);
        var detail = await GetListAsync(client, result!.ListId);
        detail.Items.Select(i => i.TitleId).Should().Equal(idB, idA, idC);
    }

    [Fact]
    public async Task Import_creates_private_list_owned_by_user_with_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, userId) = await CreateAuthenticatedClientAsync();
        var titleName = $"Private Import Title {Guid.NewGuid():N}";
        await SeedTitleAsync(titleName);
        var listName = $"My Private Import {Guid.NewGuid():N}";
        await using var server = new TextFileServer($"{titleName}\n");

        var response = await ImportAsync(client, listName, server.Url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);
        var detail = await GetListAsync(client, result!.ListId);
        detail.Name.Should().Be(listName);
        detail.Visibility.Should().Be(ListVisibility.Private);
        detail.UserId.Should().Be(userId);
    }

    [Fact]
    public async Task Other_user_cannot_read_imported_private_list()
    {
        var ct = TestContext.Current.CancellationToken;
        var (owner, _) = await CreateAuthenticatedClientAsync();
        var (other, _) = await CreateAuthenticatedClientAsync();
        var titleName = $"Other User Import Title {Guid.NewGuid():N}";
        await SeedTitleAsync(titleName);
        await using var server = new TextFileServer($"{titleName}\n");

        var response = await ImportAsync(owner, "Private Import", server.Url);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);

        var otherResponse = await other.GetAsync($"/api/tracking/lists/{result!.ListId}", ct);
        otherResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Import_response_holds_list_id_added_count_and_unmatched_lines()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var titleName = $"Response Title {Guid.NewGuid():N}";
        await SeedTitleAsync(titleName);
        await using var server = new TextFileServer(
            $"{titleName}\nUnknown One {Guid.NewGuid():N}\nUnknown Two {Guid.NewGuid():N}\n"
        );

        var response = await ImportAsync(client, "Response List", server.Url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        body.TryGetProperty("listId", out var listIdElement).Should().BeTrue();
        body.TryGetProperty("addedCount", out var addedCountElement).Should().BeTrue();
        body.TryGetProperty("unmatchedLines", out var unmatchedElement).Should().BeTrue();
        listIdElement.GetGuid().Should().NotBe(Guid.Empty);
        addedCountElement.GetInt32().Should().Be(1);
        unmatchedElement.EnumerateArray().Should().HaveCount(2);
    }

    [Fact]
    public async Task Unmatched_lines_are_reported_and_not_added()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var titleName = $"Matched Title {Guid.NewGuid():N}";
        var missingName = $"Missing Title {Guid.NewGuid():N}";
        var titleId = await SeedTitleAsync(titleName);
        await using var server = new TextFileServer($"{titleName}\n{missingName}\n");

        var response = await ImportAsync(client, "Unmatched List", server.Url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ImportListDto>(JsonOptions, ct);
        result!.AddedCount.Should().Be(1);
        result.UnmatchedLines.Should().Equal(missingName);
        var detail = await GetListAsync(client, result.ListId);
        detail.Items.Select(i => i.TitleId).Should().Equal(titleId);
        detail.Items.Should().HaveCount(1);
    }

    [Fact]
    public async Task Unauthenticated_import_returns_401()
    {
        var client = fixture.Factory.CreateClient();
        await using var server = new TextFileServer("Anything\n");

        var response = await ImportAsync(client, "Unauthorized Import", server.Url);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}

internal sealed class TextFileServer : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource cts = new();
    private readonly Task acceptLoop;
    private readonly string content;

    public TextFileServer(string content)
    {
        this.content = content;
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/titles.txt";

    private async Task AcceptLoopAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(
                    stream,
                    Encoding.ASCII,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: 1024,
                    leaveOpen: true
                );
                while (await reader.ReadLineAsync() is { Length: > 0 }) { }

                var body = Encoding.UTF8.GetBytes(content);
                var headers = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"
                );
                await stream.WriteAsync(headers);
                await stream.WriteAsync(body);
                await stream.FlushAsync();
            }
        }
        catch
        {
            // The test client may close the connection before the response is written.
        }
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        listener.Stop();
        try
        {
            await acceptLoop;
        }
        catch (OperationCanceledException) { }
        finally
        {
            cts.Dispose();
        }
    }
}
