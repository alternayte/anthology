using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthology.Kernel;
using Anthology.Modules.Catalog;
using Anthology.Modules.Identity;
using Anthology.Modules.Tracking;
using Anthology.Tests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Anthology.Tests;

public sealed class CopyListTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid OtherUserId = Guid.NewGuid();
    private static readonly Guid SourceListId = Guid.NewGuid();
    private static readonly Guid NewListId = Guid.NewGuid();
    private static readonly Guid TitleA = Guid.NewGuid();
    private static readonly Guid TitleB = Guid.NewGuid();
    private static readonly Guid TitleC = Guid.NewGuid();
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private static CuratedListState Given(params IDomainEvent[] events) =>
        events.Aggregate(CuratedListState.Initial, CuratedList.Evolve);

    private static Result<IReadOnlyList<IDomainEvent>> When(
        CuratedListState state,
        ICuratedListCommand command
    ) => CuratedList.Decide(state, command);

    // --- Decide: CopyList.Command ---

    [Fact]
    public void Copy_own_list_emits_ListCreated_then_items_in_source_order()
    {
        var state = Given(
            new ListCreated(UserId, "Original", "Source description", ListVisibility.Private, Now),
            new ItemAddedToList(TitleC, 3.0, Now),
            new ItemAddedToList(TitleA, 1.0, Now),
            new ItemAddedToList(TitleB, 2.0, Now)
        );

        var result = When(
            state,
            new CopyList.Command("Copied", UserId, SourceListId, NewListId, Now)
        );

        result.IsError.Should().BeFalse();
        result.Value.Should().HaveCount(4);
        var created = result.Value[0].Should().BeOfType<ListCreated>().Subject;
        created.UserId.Should().Be(UserId);
        created.Name.Should().Be("Copied");
        created.Description.Should().Be("Source description");
        created.Visibility.Should().Be(ListVisibility.Private);
        created.CreatedAt.Should().Be(Now);

        var added = result.Value.Skip(1).Cast<ItemAddedToList>().ToList();
        added.Select(a => a.TitleId).Should().Equal(TitleA, TitleB, TitleC);
        added.Select(a => a.Position).Should().Equal(1.0, 2.0, 3.0);
    }

    [Fact]
    public void Copy_own_private_list_succeeds()
    {
        var state = Given(
            new ListCreated(UserId, "Private", null, ListVisibility.Private, Now),
            new ItemAddedToList(TitleA, 1.0, Now)
        );

        var result = When(
            state,
            new CopyList.Command("Copy", UserId, SourceListId, NewListId, Now)
        );

        result.IsError.Should().BeFalse();
        result.Value[0].Should().BeOfType<ListCreated>();
    }

    [Fact]
    public void Copy_public_list_of_another_user_emits_ListCreated_for_signed_in_user()
    {
        var state = Given(
            new ListCreated(
                OtherUserId,
                "Shared",
                "Shared description",
                ListVisibility.PublicByLink,
                Now
            ),
            new ItemAddedToList(TitleA, 1.0, Now),
            new ItemAddedToList(TitleB, 2.0, Now)
        );

        var result = When(
            state,
            new CopyList.Command("My copy", UserId, SourceListId, NewListId, Now)
        );

        result.IsError.Should().BeFalse();
        var created = result.Value[0].Should().BeOfType<ListCreated>().Subject;
        created.UserId.Should().Be(UserId);
        created.Name.Should().Be("My copy");
        created.Description.Should().Be("Shared description");
        created.Visibility.Should().Be(ListVisibility.Private);
        result
            .Value.Skip(1)
            .Cast<ItemAddedToList>()
            .Select(a => a.TitleId)
            .Should()
            .Equal(TitleA, TitleB);
    }

    [Fact]
    public void Copy_empty_source_list_emits_only_ListCreated()
    {
        var state = Given(new ListCreated(UserId, "Empty", null, ListVisibility.PublicByLink, Now));

        var result = When(
            state,
            new CopyList.Command("Copy", UserId, SourceListId, NewListId, Now)
        );

        result.IsError.Should().BeFalse();
        result.Value.Should().ContainSingle().Which.Should().BeOfType<ListCreated>();
    }

    [Fact]
    public void Copy_private_list_of_another_user_returns_lists_not_found()
    {
        var state = Given(
            new ListCreated(OtherUserId, "Secret", null, ListVisibility.Private, Now),
            new ItemAddedToList(TitleA, 1.0, Now)
        );

        var result = When(
            state,
            new CopyList.Command("Steal", UserId, SourceListId, NewListId, Now)
        );

        result.IsError.Should().BeTrue();
        result.Error.Kind.Should().Be(ErrorKind.NotFound);
        result.Error.Code.Should().Be("lists.not_found");
    }

    [Fact]
    public void Copy_deleted_list_returns_lists_not_found()
    {
        var state = Given(
            new ListCreated(UserId, "Deleted", null, ListVisibility.Private, Now),
            new ItemAddedToList(TitleA, 1.0, Now),
            new ListDeleted(Now)
        );

        var result = When(
            state,
            new CopyList.Command("Copy", UserId, SourceListId, NewListId, Now)
        );

        result.IsError.Should().BeTrue();
        result.Error.Kind.Should().Be(ErrorKind.NotFound);
        result.Error.Code.Should().Be("lists.not_found");
    }

    [Fact]
    public void Copy_unknown_list_returns_lists_not_found()
    {
        var state = Given();

        var result = When(
            state,
            new CopyList.Command("Copy", UserId, SourceListId, NewListId, Now)
        );

        result.IsError.Should().BeTrue();
        result.Error.Kind.Should().Be(ErrorKind.NotFound);
        result.Error.Code.Should().Be("lists.not_found");
    }

    [Fact]
    public void Copy_decision_leaves_source_state_unchanged()
    {
        var state = Given(
            new ListCreated(
                OtherUserId,
                "Shared",
                "Source description",
                ListVisibility.PublicByLink,
                Now
            ),
            new ItemAddedToList(TitleA, 1.0, Now),
            new ItemAddedToList(TitleB, 2.0, Now)
        );

        var result = When(
            state,
            new CopyList.Command("Copy", UserId, SourceListId, NewListId, Now)
        );

        result.IsError.Should().BeFalse();
        state.UserId.Should().Be(OtherUserId);
        state.Name.Should().Be("Shared");
        state.Description.Should().Be("Source description");
        state.Visibility.Should().Be(ListVisibility.PublicByLink);
        state.Items.Should().HaveCount(2);
        state.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public void Validator_rejects_empty_name()
    {
        var validator = new CopyList.Validator();
        var result = validator.Validate(
            new CopyList.Command("", UserId, SourceListId, NewListId, Now)
        );
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void Validator_rejects_name_longer_than_200_characters()
    {
        var validator = new CopyList.Validator();
        var result = validator.Validate(
            new CopyList.Command(new string('a', 201), UserId, SourceListId, NewListId, Now)
        );
        result.IsValid.Should().BeFalse();
    }

    // --- Endpoint: POST /api/tracking/lists/{listId}/copy ---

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
            ExternalId = $"copy-{Guid.NewGuid():N}",
            MediaType = MediaType.Film,
            Name = name,
            Year = 2020,
            Overview = "A title seeded for list copy tests.",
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

    private static Task<HttpResponseMessage> CopyAsync(
        HttpClient client,
        Guid listId,
        string name
    ) =>
        client.PostAsJsonAsync(
            $"/api/tracking/lists/{listId}/copy",
            new { name },
            TestContext.Current.CancellationToken
        );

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

    private async Task<int> CountListsAsync(Guid userId)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TrackingDbContext>();
        return await db
            .Lists.AsNoTracking()
            .CountAsync(l => l.UserId == userId, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Copy_own_list_returns_ok_with_new_list_dto()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, userId) = await CreateAuthenticatedClientAsync();
        var titleA = await SeedTitleAsync($"First {Guid.NewGuid():N}");
        var titleB = await SeedTitleAsync($"Second {Guid.NewGuid():N}");
        var titleC = await SeedTitleAsync($"Third {Guid.NewGuid():N}");

        var source = await CreateListAsync(
            client,
            "Source List",
            "Source description",
            ListVisibility.Private
        );
        await AddItemAsync(client, source.ListId, titleA);
        await AddItemAsync(client, source.ListId, titleB);
        await AddItemAsync(client, source.ListId, titleC);

        var response = await CopyAsync(client, source.ListId, "Copied List");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var copied = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        copied.Should().NotBeNull();
        copied!.ListId.Should().NotBe(source.ListId);
        copied.Name.Should().Be("Copied List");
        copied.Description.Should().Be("Source description");
        copied.Visibility.Should().Be(ListVisibility.Private);
        copied.ItemCount.Should().Be(3);

        var detail = await GetListAsync(client, copied.ListId);
        detail.UserId.Should().Be(userId);
        detail.Name.Should().Be("Copied List");
        detail.Description.Should().Be("Source description");
        detail.Visibility.Should().Be(ListVisibility.Private);
        detail.Items.Select(i => i.TitleId).Should().Equal(titleA, titleB, titleC);
    }

    [Fact]
    public async Task Copy_reads_name_from_json_body_field_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, _) = await CreateAuthenticatedClientAsync();
        var source = await CreateListAsync(client, "Source", null, ListVisibility.Private);

        using var content = new StringContent(
            "{\"name\":\"Name From Body\"}",
            Encoding.UTF8,
            "application/json"
        );
        var response = await client.PostAsync(
            $"/api/tracking/lists/{source.ListId}/copy",
            content,
            ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var copied = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        copied.Should().NotBeNull();
        copied!.Name.Should().Be("Name From Body");
    }

    [Fact]
    public async Task Copy_public_by_link_list_of_another_user_belongs_to_signed_in_user()
    {
        var ct = TestContext.Current.CancellationToken;
        var (clientA, userA) = await CreateAuthenticatedClientAsync();
        var (clientB, userB) = await CreateAuthenticatedClientAsync();
        var titleA = await SeedTitleAsync($"Shared A {Guid.NewGuid():N}");
        var titleB = await SeedTitleAsync($"Shared B {Guid.NewGuid():N}");

        var source = await CreateListAsync(
            clientA,
            "Shared List",
            "Shared description",
            ListVisibility.PublicByLink
        );
        await AddItemAsync(clientA, source.ListId, titleA);
        await AddItemAsync(clientA, source.ListId, titleB);

        var response = await CopyAsync(clientB, source.ListId, "Shared Copy");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var copied = await response.Content.ReadFromJsonAsync<CuratedListDto>(JsonOptions, ct);
        copied.Should().NotBeNull();
        copied!.ListId.Should().NotBe(source.ListId);
        copied.Name.Should().Be("Shared Copy");
        copied.Description.Should().Be("Shared description");
        copied.Visibility.Should().Be(ListVisibility.Private);
        copied.ItemCount.Should().Be(2);

        var detail = await GetListAsync(clientB, copied.ListId);
        detail.UserId.Should().Be(userB);
        detail.Items.Select(i => i.TitleId).Should().Equal(titleA, titleB);

        var listsForB = await clientB.GetFromJsonAsync<List<GetUserLists.ListSummaryDto>>(
            "/api/tracking/lists",
            JsonOptions,
            ct
        );
        listsForB.Should().Contain(l => l.ListId == copied.ListId && l.Name == "Shared Copy");

        var listsForA = await clientA.GetFromJsonAsync<List<GetUserLists.ListSummaryDto>>(
            "/api/tracking/lists",
            JsonOptions,
            ct
        );
        listsForA.Should().NotContain(l => l.ListId == copied.ListId);
        var sourceDetail = await GetListAsync(clientA, source.ListId);
        sourceDetail.UserId.Should().Be(userA);
    }

    [Fact]
    public async Task Copy_private_list_of_another_user_returns_404_lists_not_found()
    {
        var ct = TestContext.Current.CancellationToken;
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var (clientB, userB) = await CreateAuthenticatedClientAsync();
        var source = await CreateListAsync(
            clientA,
            "Private List",
            "Secret",
            ListVisibility.Private
        );
        var before = await CountListsAsync(userB);

        var response = await CopyAsync(clientB, source.ListId, "Should Not Exist");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(response)).Should().Be("lists.not_found");
        (await CountListsAsync(userB)).Should().Be(before);
    }

    [Fact]
    public async Task Copy_deleted_list_returns_404_lists_not_found_and_creates_no_list()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, userId) = await CreateAuthenticatedClientAsync();
        var source = await CreateListAsync(client, "Deleted List", null, ListVisibility.Private);
        var deleteResponse = await client.DeleteAsync($"/api/tracking/lists/{source.ListId}", ct);
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var before = await CountListsAsync(userId);

        var response = await CopyAsync(client, source.ListId, "Should Not Exist");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(response)).Should().Be("lists.not_found");
        (await CountListsAsync(userId)).Should().Be(before);
    }

    [Fact]
    public async Task Copy_unknown_list_returns_404_lists_not_found_and_creates_no_list()
    {
        var (client, userId) = await CreateAuthenticatedClientAsync();
        var before = await CountListsAsync(userId);

        var response = await CopyAsync(client, Guid.NewGuid(), "Should Not Exist");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadProblemTitleAsync(response)).Should().Be("lists.not_found");
        (await CountListsAsync(userId)).Should().Be(before);
    }

    [Fact]
    public async Task Copy_with_empty_name_returns_400()
    {
        var (client, _) = await CreateAuthenticatedClientAsync();
        var source = await CreateListAsync(client, "Source", null, ListVisibility.Private);

        var response = await CopyAsync(client, source.ListId, "");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Copy_with_name_longer_than_200_characters_returns_400()
    {
        var (client, _) = await CreateAuthenticatedClientAsync();
        var source = await CreateListAsync(client, "Source", null, ListVisibility.Private);

        var response = await CopyAsync(client, source.ListId, new string('a', 201));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Copy_without_sign_in_returns_401()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            $"/api/tracking/lists/{Guid.NewGuid()}/copy",
            new { name = "No Auth" },
            ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Copy_does_not_change_source_list()
    {
        var ct = TestContext.Current.CancellationToken;
        var (clientA, _) = await CreateAuthenticatedClientAsync();
        var (clientB, _) = await CreateAuthenticatedClientAsync();
        var titleA = await SeedTitleAsync($"Unchanged A {Guid.NewGuid():N}");
        var titleB = await SeedTitleAsync($"Unchanged B {Guid.NewGuid():N}");

        var source = await CreateListAsync(
            clientA,
            "Original Name",
            "Original description",
            ListVisibility.PublicByLink
        );
        await AddItemAsync(clientA, source.ListId, titleA);
        await AddItemAsync(clientA, source.ListId, titleB);
        var before = await GetListAsync(clientA, source.ListId);

        var response = await CopyAsync(clientB, source.ListId, "Copy Name");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await GetListAsync(clientA, source.ListId);
        after.ListId.Should().Be(source.ListId);
        after.Name.Should().Be(before.Name);
        after.Description.Should().Be(before.Description);
        after.Visibility.Should().Be(before.Visibility);
        after.Items.Select(i => i.TitleId).Should().Equal(before.Items.Select(i => i.TitleId));
        after.Items.Select(i => i.Position).Should().Equal(before.Items.Select(i => i.Position));
        after.Visibility.Should().Be(ListVisibility.PublicByLink);
    }
}
