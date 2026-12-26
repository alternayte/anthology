using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Anthology.Modules.Tracking;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Anthology.Tests;

public sealed class ListImportAddressTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.255")]
    [InlineData("::1")]
    [InlineData("10.0.0.1")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.0.1")]
    [InlineData("169.254.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456:789a::1")]
    [InlineData("64:ff9b::1")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("2002::")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("2001::")]
    [InlineData("2001:0:7f00:1::")]
    public void IsBlockedAddress_blocks_non_public_and_transition_addresses(string address)
    {
        ImportList.IsBlockedAddress(IPAddress.Parse(address)).Should().BeTrue();
    }

    [Theory]
    [InlineData("192.88.99.0")]
    [InlineData("192.88.99.1")]
    [InlineData("192.88.99.255")]
    [InlineData("::ffff:192.88.99.1")]
    [InlineData("100::")]
    [InlineData("100::1")]
    [InlineData("100:0:0:0:ffff:ffff:ffff:ffff")]
    [InlineData("2001:2::")]
    [InlineData("2001:2:0:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("2001:10::")]
    [InlineData("2001:1f:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("2001:20::")]
    [InlineData("2001:2f:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("3fff::")]
    [InlineData("3fff:fff:ffff:ffff:ffff:ffff:ffff:ffff")]
    public void IsBlockedAddress_blocks_new_reserved_ranges(string address)
    {
        ImportList.IsBlockedAddress(IPAddress.Parse(address)).Should().BeTrue();
    }

    [Theory]
    [InlineData("192.88.98.255")]
    [InlineData("192.88.100.0")]
    [InlineData("ff:ffff:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("100:0:0:1::")]
    [InlineData("2001:1:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("2001:2:1::")]
    [InlineData("2001:f:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("2001:30::")]
    [InlineData("3ffe:ffff:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("3fff:1000::")]
    public void IsBlockedAddress_allows_public_addresses_adjacent_to_new_reserved_ranges(
        string address
    )
    {
        ImportList.IsBlockedAddress(IPAddress.Parse(address)).Should().BeFalse();
    }
}

public sealed class ListImportAddressIntegrationTests(WebAppFixture fixture)
    : IClassFixture<WebAppFixture>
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

    private WebApplicationFactory<Program> CreateFactory(bool allowPrivateAddresses) =>
        fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["ImportList:AllowPrivateAddresses"] = allowPrivateAddresses
                                ? "true"
                                : "false",
                        }
                    )
            )
        );

    [Fact]
    public async Task Import_from_loopback_with_private_addresses_disallowed_returns_422_and_creates_no_list()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = CreateFactory(allowPrivateAddresses: false);
        var client = await AuthHelper.CreateAuthenticatedClientAsync(factory, ct);
        await using var server = new RecordingLoopbackServer("A title\n");

        var response = await client.PostAsJsonAsync(
            "/api/tracking/lists/import",
            new { Name = "Blocked Import", Url = server.Url },
            ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        body.RootElement.GetProperty("title").GetString().Should().Be("lists.import_fetch_failed");
        body.RootElement.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();

        await Task.Delay(50, ct);
        server.RequestCount.Should().Be(0);

        var listsResponse = await client.GetAsync("/api/tracking/lists", ct);
        listsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var lists = await listsResponse.Content.ReadFromJsonAsync<
            List<GetUserLists.ListSummaryDto>
        >(JsonOptions, ct);
        lists.Should().NotBeNull();
        lists!.Should().BeEmpty();
    }

    private sealed class RecordingLoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private readonly string content;
        private int requestCount;

        public RecordingLoopbackServer(string content)
        {
            this.content = content;
            listener.Start();
            acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int RequestCount => Volatile.Read(ref requestCount);

        public string Url =>
            $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/titles.txt";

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

                Interlocked.Increment(ref requestCount);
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

                    var bytes = Encoding.UTF8.GetBytes(content);
                    var headers = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"
                    );
                    await stream.WriteAsync(headers);
                    await stream.WriteAsync(bytes);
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
}
