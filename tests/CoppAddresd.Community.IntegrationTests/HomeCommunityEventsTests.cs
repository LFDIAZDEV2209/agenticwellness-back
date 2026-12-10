using System.Text.Json;
using CoppAddresd.Community.Entities;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Community.IntegrationTests;

public sealed class HomeCommunityEventsTests : IAsyncLifetime
{
    private const string Query = "{ homeCommunityEvents { id clubId clubName title startsAt } }";
    private readonly CommunityTestDatabase _database = new();
    private CommunityTestContext Factory => _database.Available
        ? new(_database.ConnectionString)
        : throw new InvalidOperationException("COP_TEST_DB_CONNECTION is required for Home Community tests.");

    public Task InitializeAsync() => _database.InitializeAsync();
    public Task DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task HomeCommunityEvents_ReturnsOnlyUpcomingVisibleEventsInStartOrder()
    {
        await using var db = Factory.Create();
        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var member = await CommunityTestData.SeedProfileAsync(db, userId, "Paciente QA");
        var host = await CommunityTestData.SeedProfileAsync(db, Guid.NewGuid(), "Anfitrión QA");
        var visible = ClubFor(host, "public");
        var joined = ClubFor(host, "joined", ClubVisibility.Privado);
        var pending = ClubFor(host, "pending", ClubVisibility.Privado);
        var invitation = ClubFor(host, "invite", ClubVisibility.Invitacion);
        var archived = ClubFor(host, "archived");
        archived.Status = ClubStatus.Archivado;
        db.Clubs.AddRange(visible, joined, pending, invitation, archived);
        db.ClubMembers.AddRange(
            new ClubMember { ClubId = joined.Id, ProfileId = member.Id },
            new ClubMember { ClubId = pending.Id, ProfileId = member.Id, Status = ClubMemberStatus.Pendiente });

        var first = EventFor(joined, now.AddHours(1), "Members only");
        var second = EventFor(visible, now.AddHours(2), "Public event");
        var third = EventFor(visible, now.AddHours(3), "Public waitlist", ClubEventStatus.Lleno);
        var fourth = EventFor(visible, now.AddHours(4), "Beyond the first three");
        db.ClubEvents.AddRange(fourth, third, second, first,
            EventFor(visible, now.AddHours(-2), "Past"),
            EventFor(visible, now.AddMinutes(5), "Cancelled", ClubEventStatus.Cancelado),
            EventFor(visible, now.AddMinutes(8), "Closed", ClubEventStatus.Finalizado),
            EventFor(pending, now.AddMinutes(10), "Not a member"),
            EventFor(invitation, now.AddMinutes(11), "Invitation only"),
            EventFor(archived, now.AddMinutes(12), "Archived club"));
        await db.SaveChangesAsync();

        await using var memberClient = await BlockingGraphQlClient.CreateAsync(_database.ConnectionString, userId);
        var items = (await ReadAsync(memberClient)).EnumerateArray().ToArray();
        Assert.Equal(new[] { first.Id, second.Id, third.Id }, items.Select(Id).ToArray());
        Assert.Equal(joined.Id, items[0].GetProperty("clubId").GetGuid());
        Assert.Equal(joined.Name, items[0].GetProperty("clubName").GetString());
        Assert.Equal(first.Title, items[0].GetProperty("title").GetString());
        Assert.True(items[0].GetProperty("startsAt").GetDateTimeOffset() > now);

        var guestId = Guid.NewGuid();
        await using var guest = await BlockingGraphQlClient.CreateAsync(_database.ConnectionString, guestId);
        Assert.Equal(new[] { second.Id, third.Id, fourth.Id }, (await ReadAsync(guest)).EnumerateArray().Select(Id));
        Assert.False(await db.Profiles.AsNoTracking().AnyAsync(p => p.UserId == guestId));

        member.Status = ProfileStatus.Banned;
        await db.SaveChangesAsync();
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(memberClient)).ValueKind);
    }

    [Fact]
    public async Task HomeCommunityEvents_DistinguishesEmptyAgendaFromUnauthorizedAccess()
    {
        var userId = Guid.NewGuid();
        _ = Factory; // Require the isolated PostgreSQL fixture.
        await using var app = await BlockingGraphQlClient.CreateAsync(_database.ConnectionString, userId);
        await using var erp = await BlockingGraphQlClient.CreateAsync(_database.ConnectionString, userId, audience: "erp");
        await using var anonymous = await BlockingGraphQlClient.CreateAsync(_database.ConnectionString, null);
        Assert.Empty((await ReadAsync(app)).EnumerateArray());
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(erp)).ValueKind);
        await anonymous.ExecuteAsync(Query, expectErrors: true);
    }

    private static async Task<JsonElement> ReadAsync(BlockingGraphQlClient client) =>
        (await client.ExecuteAsync(Query)).GetProperty("data").GetProperty("homeCommunityEvents");

    private static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();

    private static Club ClubFor(Profile host, string name, ClubVisibility visibility = ClubVisibility.Publico) =>
        new() { Id = Guid.NewGuid(), Name = name, Slug = name, Description = "Test", Category = "Wellness",
            CreatedByProfileId = host.Id, Visibility = visibility };

    private static ClubEvent EventFor(Club club, DateTime startsAt, string title, ClubEventStatus status = ClubEventStatus.Abierto) =>
        new() { Id = Guid.NewGuid(), ClubId = club.Id, Title = title, Description = "Test",
            StartsAt = startsAt, EndsAt = startsAt.AddHours(1), Status = status };
}
