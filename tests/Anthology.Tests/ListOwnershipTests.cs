using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthology.Modules.Catalog;
using Anthology.Modules.Identity;
using Anthology.Modules.Tracking;
using Anthology.Tests.Fixtures;
using Deedbox;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Anthology.Tests;

public sealed class ListOwnershipTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private async Task<(HttpClient Client, Guid UserId)> CreateAuthenticatedClientAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var email = $"test-{Guid.NewGuid():N}@example.com";
        var password = "TestPassword123";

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

    private async Task<Guid> SeedTitleAsync(string name)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var catalogDb = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var title = new Title
        {
            TitleId = Guid.NewGuid(),
            ExternalId = $"ownership-{Guid.NewGuid():N}",
            MediaType = MediaType.Film,
            Name = name,
            Year = 2020,
            Overview = "A title seeded for list ownership tests.",
        };
        catalogDb.Titles.Add(title);
        await catalogDb.SaveChangesAsync(TestContext.Current.CancellationToken);
        return title.TitleId;
    }

    private static async Task<CuratedListDto> CreateListAsync(
        HttpClient client,
        string name,
        string? description,
        ListVisibility visibility
    )
    {
        var ct = TestContext.Current.CancellationToken;
        var response = await client.PostAsJsonAsync(
            "/api/tracking/lists",
            new
            {
                Name = name,
                Description = description,
                Visibility = visibility.ToString(),
            },
            ct
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var created = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        created.Should().NotBeNull();
        return created!;
    }

    private static async Task AddItemAsync(HttpClient client, Guid listId, Guid titleId)
    {
        var response = await client.PostAsJsonAsync(
            $"/api/tracking/lists/{listId}/items",
            new { TitleId = titleId },
            TestContext.Current.CancellationToken
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<GetList.ListDetailDto> GetListAsync(HttpClient client, Guid listId)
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

    private static async Task<string> ReadProblemTitleAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("title", out var title).Should().BeTrue();
        return title.GetString() ?? "";
    }

    private async Task<CuratedListState> LoadStateAsync(Guid listId)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var loaded = await store.Load<CuratedListState>(
            StreamId.From(listId),
            TestContext.Current.CancellationToken
        );
        return loaded.State;
    }

    private static void AssertSameList(GetList.ListDetailDto before, GetList.ListDetailDto after)
    {
        after.Name.Should().Be(before.Name);
        after.Description.Should().Be(before.Description);
        after.Visibility.Should().Be(before.Visibility);
        after.UserId.Should().Be(before.UserId);
        after
            .Items.Select(i => (i.TitleId, i.Position))
            .Should()
            .Equal(before.Items.Select(i => (i.TitleId, i.Position)));
    }

    private static Task<HttpResponseMessage> SendUpdateAsync(
        HttpClient client,
        Guid listId,
        string name = "Changed",
        string? description = "Changed description",
        string visibility = "Private"
    ) =>
        client.PutAsJsonAsync(
            $"/api/tracking/lists/{listId}",
            new
            {
                Name = name,
                Description = description,
                Visibility = visibility,
            },
            TestContext.Current.CancellationToken
        );

    private static Task<HttpResponseMessage> SendDeleteAsync(HttpClient client, Guid listId) =>
        client.DeleteAsync($"/api/tracking/lists/{listId}", TestContext.Current.CancellationToken);

    private static Task<HttpResponseMessage> SendAddItemAsync(
        HttpClient client,
        Guid listId,
        Guid titleId
    ) =>
        client.PostAsJsonAsync(
            $"/api/tracking/lists/{listId}/items",
            new { TitleId = titleId },
            TestContext.Current.CancellationToken
        );

    private static Task<HttpResponseMessage> SendRemoveItemAsync(
        HttpClient client,
        Guid listId,
        Guid titleId
    ) =>
        client.DeleteAsync(
            $"/api/tracking/lists/{listId}/items/{titleId}",
            TestContext.Current.CancellationToken
        );

    private static Task<HttpResponseMessage> SendReorderItemAsync(
        HttpClient client,
        Guid listId,
        Guid titleId,
        Guid? afterTitleId
    ) =>
        client.PutAsJsonAsync(
            $"/api/tracking/lists/{listId}/items/{titleId}/position",
            new { AfterTitleId = afterTitleId },
            TestContext.Current.CancellationToken
        );

    [Fact]
    public async Task Non_owner_update_returns_404_lists_not_found_and_leaves_list_unchanged()
    {
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var (clientB, _) = await CreateAuthenticatedClientAsync();
        var list = await CreateListAsync(
            clientA,
            "Private List",
            "Original description",
            ListVisibility.Private
        );
        var before = await GetListAsync(clientA, list.ListId);

        var response = await SendUpdateAsync(
            clientB,
            list.ListId,
            "Hijacked",
            "Hijacked description",
            "PublicByLink"
        );

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(response)).Should().Be("lists.not_found");
        AssertSameList(before, await GetListAsync(clientA, list.ListId));
    }

    [Fact]
    public async Task Non_owner_delete_returns_404_lists_not_found_and_keeps_list()
    {
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var (clientB, _) = await CreateAuthenticatedClientAsync();
        var list = await CreateListAsync(
            clientA,
            "Private List",
            "Original description",
            ListVisibility.Private
        );
        var before = await GetListAsync(clientA, list.ListId);

        var response = await SendDeleteAsync(clientB, list.ListId);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(response)).Should().Be("lists.not_found");
        AssertSameList(before, await GetListAsync(clientA, list.ListId));
    }

    [Fact]
    public async Task Non_owner_add_item_returns_404_lists_not_found_and_adds_no_item()
    {
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var (clientB, _) = await CreateAuthenticatedClientAsync();
        var titleA = await SeedTitleAsync($"Owner {Guid.NewGuid():N}");
        var titleB = await SeedTitleAsync($"Other {Guid.NewGuid():N}");
        var list = await CreateListAsync(clientA, "Private List", null, ListVisibility.Private);
        await AddItemAsync(clientA, list.ListId, titleA);
        var before = await GetListAsync(clientA, list.ListId);

        var response = await SendAddItemAsync(clientB, list.ListId, titleB);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(response)).Should().Be("lists.not_found");
        AssertSameList(before, await GetListAsync(clientA, list.ListId));
    }

    [Fact]
    public async Task Non_owner_remove_item_returns_404_lists_not_found_and_keeps_item()
    {
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var (clientB, _) = await CreateAuthenticatedClientAsync();
        var titleA = await SeedTitleAsync($"Owner {Guid.NewGuid():N}");
        var list = await CreateListAsync(clientA, "Private List", null, ListVisibility.Private);
        await AddItemAsync(clientA, list.ListId, titleA);
        var before = await GetListAsync(clientA, list.ListId);

        var response = await SendRemoveItemAsync(clientB, list.ListId, titleA);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(response)).Should().Be("lists.not_found");
        AssertSameList(before, await GetListAsync(clientA, list.ListId));
    }

    [Fact]
    public async Task Non_owner_reorder_item_returns_404_lists_not_found_and_keeps_order()
    {
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var (clientB, _) = await CreateAuthenticatedClientAsync();
        var titleA = await SeedTitleAsync($"First {Guid.NewGuid():N}");
        var titleB = await SeedTitleAsync($"Second {Guid.NewGuid():N}");
        var list = await CreateListAsync(clientA, "Private List", null, ListVisibility.Private);
        await AddItemAsync(clientA, list.ListId, titleA);
        await AddItemAsync(clientA, list.ListId, titleB);
        var before = await GetListAsync(clientA, list.ListId);

        var response = await SendReorderItemAsync(clientB, list.ListId, titleA, titleB);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(response)).Should().Be("lists.not_found");
        AssertSameList(before, await GetListAsync(clientA, list.ListId));
    }

    [Fact]
    public async Task Public_by_link_list_cannot_be_changed_by_another_user()
    {
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var (clientB, _) = await CreateAuthenticatedClientAsync();
        var titleA = await SeedTitleAsync($"Public A {Guid.NewGuid():N}");
        var titleB = await SeedTitleAsync($"Public B {Guid.NewGuid():N}");
        var titleC = await SeedTitleAsync($"Public C {Guid.NewGuid():N}");
        var list = await CreateListAsync(
            clientA,
            "Public List",
            "Shared description",
            ListVisibility.PublicByLink
        );
        await AddItemAsync(clientA, list.ListId, titleA);
        await AddItemAsync(clientA, list.ListId, titleB);
        var before = await GetListAsync(clientA, list.ListId);

        var update = await SendUpdateAsync(
            clientB,
            list.ListId,
            "Hijacked",
            "Hijacked description",
            "Private"
        );
        update.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(update)).Should().Be("lists.not_found");
        AssertSameList(before, await GetListAsync(clientA, list.ListId));

        var add = await SendAddItemAsync(clientB, list.ListId, titleC);
        add.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(add)).Should().Be("lists.not_found");
        AssertSameList(before, await GetListAsync(clientA, list.ListId));

        var remove = await SendRemoveItemAsync(clientB, list.ListId, titleA);
        remove.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(remove)).Should().Be("lists.not_found");
        AssertSameList(before, await GetListAsync(clientA, list.ListId));

        var reorder = await SendReorderItemAsync(clientB, list.ListId, titleA, titleB);
        reorder.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(reorder)).Should().Be("lists.not_found");
        AssertSameList(before, await GetListAsync(clientA, list.ListId));

        var delete = await SendDeleteAsync(clientB, list.ListId);
        delete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(delete)).Should().Be("lists.not_found");
        AssertSameList(before, await GetListAsync(clientA, list.ListId));
    }

    [Fact]
    public async Task Deleted_list_cannot_be_changed_by_another_user()
    {
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var (clientB, _) = await CreateAuthenticatedClientAsync();
        var titleA = await SeedTitleAsync($"Deleted A {Guid.NewGuid():N}");
        var titleB = await SeedTitleAsync($"Deleted B {Guid.NewGuid():N}");
        var list = await CreateListAsync(
            clientA,
            "Deleted List",
            "Original description",
            ListVisibility.Private
        );
        await AddItemAsync(clientA, list.ListId, titleA);
        var deleted = await SendDeleteAsync(clientA, list.ListId);
        deleted.StatusCode.Should().Be(HttpStatusCode.OK);
        var before = await LoadStateAsync(list.ListId);

        var update = await SendUpdateAsync(
            clientB,
            list.ListId,
            "Hijacked",
            "Hijacked description",
            "PublicByLink"
        );
        update.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(update)).Should().Be("lists.not_found");

        var delete = await SendDeleteAsync(clientB, list.ListId);
        delete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(delete)).Should().Be("lists.not_found");

        var add = await SendAddItemAsync(clientB, list.ListId, titleB);
        add.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(add)).Should().Be("lists.not_found");

        var remove = await SendRemoveItemAsync(clientB, list.ListId, titleA);
        remove.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(remove)).Should().Be("lists.not_found");

        var reorder = await SendReorderItemAsync(clientB, list.ListId, titleA, null);
        reorder.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(reorder)).Should().Be("lists.not_found");

        var after = await LoadStateAsync(list.ListId);
        after.Version.Should().Be(before.Version);
        after.IsDeleted.Should().BeTrue();
        after.Name.Should().Be(before.Name);
        after.Description.Should().Be(before.Description);
        after.Visibility.Should().Be(before.Visibility);
        after.UserId.Should().Be(before.UserId);
        after.Items.Should().BeEquivalentTo(before.Items);
    }

    [Fact]
    public async Task Owner_update_returns_200_and_sets_new_name()
    {
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var list = await CreateListAsync(
            clientA,
            "Original List",
            "Original description",
            ListVisibility.Private
        );

        var response = await SendUpdateAsync(
            clientA,
            list.ListId,
            "Renamed List",
            "Updated description",
            "PublicByLink"
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await GetListAsync(clientA, list.ListId);
        after.Name.Should().Be("Renamed List");
        after.Description.Should().Be("Updated description");
        after.Visibility.Should().Be(ListVisibility.PublicByLink);
    }

    [Fact]
    public async Task Owner_remove_item_returns_200_and_removes_title()
    {
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var titleA = await SeedTitleAsync($"Owner remove A {Guid.NewGuid():N}");
        var titleB = await SeedTitleAsync($"Owner remove B {Guid.NewGuid():N}");
        var list = await CreateListAsync(clientA, "Owner List", null, ListVisibility.Private);
        await AddItemAsync(clientA, list.ListId, titleA);
        await AddItemAsync(clientA, list.ListId, titleB);

        var response = await SendRemoveItemAsync(clientA, list.ListId, titleA);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await GetListAsync(clientA, list.ListId);
        after.Items.Select(i => i.TitleId).Should().Equal(titleB);
    }

    [Fact]
    public async Task Owner_reorder_item_returns_200_and_changes_order()
    {
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var titleA = await SeedTitleAsync($"Owner reorder A {Guid.NewGuid():N}");
        var titleB = await SeedTitleAsync($"Owner reorder B {Guid.NewGuid():N}");
        var list = await CreateListAsync(clientA, "Owner List", null, ListVisibility.Private);
        await AddItemAsync(clientA, list.ListId, titleA);
        await AddItemAsync(clientA, list.ListId, titleB);

        var response = await SendReorderItemAsync(clientA, list.ListId, titleA, titleB);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await GetListAsync(clientA, list.ListId);
        after.Items.Select(i => i.TitleId).Should().Equal(titleB, titleA);
    }
}
