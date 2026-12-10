using System.Globalization;
using System.Text.Json;
using CoppAddresd.Community.Entities;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Community.IntegrationTests;

/// <summary>Contrato GraphQL real con PostgreSQL descartable; ranking aislado de otros tests del feed.</summary>
public sealed class HomeCommunityHighlightTests : IAsyncLifetime
{
    private const string Highlight = "{ homeCommunityHighlight { id excerpt authorName publishedAt pinned imageUrl } }";
    private readonly CommunityTestDatabase _database = new();
    private CommunityTestContext Factory => _database.Available
        ? new(_database.ConnectionString)
        : throw new InvalidOperationException("COP_TEST_DB_CONNECTION is required for Home Community tests.");

    public Task InitializeAsync() => _database.InitializeAsync();
    public Task DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task HomeCommunity_UsesCuratedThenNewestGlobalPostWithoutCreatingAProfile()
    {
        await using var db = Factory.Create();
        var now = DateTime.UtcNow;
        var viewer = Guid.NewGuid();
        var author = await CommunityTestData.SeedProfileAsync(db, Guid.NewGuid(), "Equipo de bienestar QA");
        var banned = await CommunityTestData.SeedProfileAsync(db, Guid.NewGuid(), "Perfil suspendido QA");
        banned.Status = ProfileStatus.Banned;
        var club = new Club
        {
            Id = Guid.NewGuid(), Slug = "home-private-qa", Name = "Club privado QA",
            Description = "Synthetic", Category = "Wellness",
            CreatedByProfileId = author.Id, Visibility = ClubVisibility.Privado
        };
        db.Clubs.Add(club);

        var pinned = MakePost(author, now.AddDays(-7), "  Comparte\n una meta   " + string.Concat(Enumerable.Repeat("🌱", 180)));
        pinned.Pinned = true;
        pinned.PinnedOrder = 1;
        var laterPin = MakePost(author, now.AddDays(-6), "Segundo fijado");
        laterPin.Pinned = true;
        laterPin.PinnedOrder = 2;
        var newest = MakePost(author, now.AddMinutes(-2), "Un nuevo post general");
        var pinnedText = MakePost(author, now.AddMinutes(-1), "Texto fijado");
        pinnedText.Pinned = true;
        pinnedText.Type = PostType.Texto;
        pinnedText.ImageKey = null;
        var pinnedVideo = MakePost(author, now.AddMinutes(-1), "Video fijado");
        pinnedVideo.Pinned = true;
        pinnedVideo.Type = null; // Publicación antigua sin Type.
        pinnedVideo.ImageKey = "community/posts/legacy.MP4";
        var oldPortal = MakePost(author, now.AddDays(-40), "Fuera de la ventana");
        oldPortal.Pinned = true;

        var future = MakePost(author, now.AddMinutes(-1), "Aún no publicado");
        future.Pinned = true;
        future.ScheduledFor = now.AddDays(1);
        var segment = MakePost(author, now.AddMinutes(-1), "Solo audiencia segmentada");
        segment.Pinned = true;
        segment.Destination = PostDestination.SoloInactivos;
        var clubPost = MakePost(author, now.AddMinutes(-1), "Solo un club");
        clubPost.Pinned = true;
        clubPost.ClubId = club.Id;
        clubPost.ClubStatus = ClubPostStatus.Publicado;
        clubPost.ClubVisibility = ClubPostVisibility.Privado;
        var deleted = MakePost(author, now.AddMinutes(-1), "Eliminado");
        deleted.Pinned = true;
        deleted.DeletedAt = now;
        var inactive = MakePost(banned, now.AddMinutes(-1), "Autor suspendido");
        inactive.Pinned = true;
        var blank = MakePost(author, now.AddMinutes(-1), " \t\n ");
        blank.Pinned = true;

        db.Posts.AddRange(pinned, laterPin, newest, pinnedText, pinnedVideo, oldPortal, future, segment, clubPost, deleted, inactive, blank);
        await db.SaveChangesAsync();

        await using var client = await ClientAsync(viewer);
        var preview = await ReadAsync(client);
        Assert.Equal(pinned.Id, preview.GetProperty("id").GetGuid());
        Assert.Equal(author.DisplayName, preview.GetProperty("authorName").GetString());
        Assert.True(preview.GetProperty("pinned").GetBoolean());
        Assert.StartsWith($"/storage/{pinned.ImageKey}?sig=", preview.GetProperty("imageUrl").GetString());
        var excerpt = preview.GetProperty("excerpt").GetString()!;
        Assert.StartsWith("Comparte una meta ", excerpt);
        Assert.EndsWith("…", excerpt);
        Assert.Equal(160, new StringInfo(excerpt).LengthInTextElements);
        Assert.Equal(pinned.Body, (await DetailAsync(client, pinned.Id)).GetProperty("body").GetString());
        Assert.Equal(newest.Id, (await DetailAsync(client, newest.Id)).GetProperty("id").GetGuid());
        foreach (var excluded in new[] { future, segment, clubPost, deleted, inactive, blank })
            Assert.Equal(JsonValueKind.Null, (await DetailAsync(client, excluded.Id)).ValueKind);
        Assert.False(await db.Profiles.AsNoTracking().AnyAsync(p => p.UserId == viewer));

        pinned.DeletedAt = now;
        laterPin.Pinned = false;
        await db.SaveChangesAsync();
        Assert.Equal(newest.Id, (await ReadAsync(client)).GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, (await DetailAsync(client, pinned.Id)).ValueKind);

        laterPin.DeletedAt = now;
        newest.DeletedAt = now;
        await db.SaveChangesAsync();
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(client)).ValueKind);
        Assert.Equal(pinnedText.Id, (await DetailAsync(client, pinnedText.Id)).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task HomeCommunity_RequiresAppIdentityAndRevalidatesBlocksInBothDirections()
    {
        await using var db = Factory.Create();
        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var authorId = Guid.NewGuid();
        var patient = await CommunityTestData.SeedProfileAsync(db, userId, "Paciente QA");
        var author = await CommunityTestData.SeedProfileAsync(db, authorId, "Autor QA");
        var post = MakePost(author, now.AddMinutes(-1), "Visible until blocked");
        db.Posts.Add(post);
        await db.SaveChangesAsync();
        await using var patientClient = await ClientAsync(userId);
        await using var authorClient = await ClientAsync(authorId);
        await using var erp = await BlockingGraphQlClient.CreateAsync(_database.ConnectionString, userId, audience: "erp");
        await using var anonymous = await ClientAsync(null);
        await anonymous.ExecuteAsync(Highlight, expectErrors: true);
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(erp)).ValueKind);
        Assert.Equal(post.Id, (await ReadAsync(patientClient)).GetProperty("id").GetGuid());

        await authorClient.BlockAsync(patient.Id);
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(patientClient)).ValueKind);
        Assert.Equal(JsonValueKind.Null, (await DetailAsync(patientClient, post.Id)).ValueKind);
        await authorClient.UnblockAsync(patient.Id);
        await patientClient.BlockAsync(author.Id);
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(patientClient)).ValueKind);
        await patientClient.UnblockAsync(author.Id);
        Assert.Equal(post.Id, (await ReadAsync(patientClient)).GetProperty("id").GetGuid());

        patient.Status = ProfileStatus.Banned;
        await db.SaveChangesAsync();
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(patientClient)).ValueKind);
        Assert.Equal(JsonValueKind.Null, (await DetailAsync(patientClient, post.Id)).ValueKind);
    }

    private Task<BlockingGraphQlClient> ClientAsync(Guid? userId) =>
        BlockingGraphQlClient.CreateAsync(_database.ConnectionString, userId);

    private static async Task<JsonElement> ReadAsync(BlockingGraphQlClient client) =>
        (await client.ExecuteAsync(Highlight)).GetProperty("data").GetProperty("homeCommunityHighlight");

    private static async Task<JsonElement> DetailAsync(BlockingGraphQlClient client, Guid id) =>
        (await client.ExecuteAsync($$"""{ homeCommunityPost(id: "{{id}}") { id body } }"""))
            .GetProperty("data").GetProperty("homeCommunityPost");

    private static Post MakePost(Profile profile, DateTime createdAt, string body) =>
        new() { Id = Guid.NewGuid(), ProfileId = profile.Id, Body = body, CreatedAt = createdAt,
            Type = PostType.Imagen, ImageKey = $"community/posts/{Guid.NewGuid():N}.webp" };
}
