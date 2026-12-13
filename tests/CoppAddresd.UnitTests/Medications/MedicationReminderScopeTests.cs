using CoppAddresd.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using static CoppAddresd.Infrastructure.Services.MedicationReminderTestScope;

namespace CoppAddresd.UnitTests.Medications;

public sealed class MedicationReminderScopeTests
{
    private static IConfiguration Config(string? ids, bool demo = true, bool enabled = false)
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Medications:DemoRemindersOnly"] = demo.ToString(),
            ["Medications:DemoReminderUserIds"] = ids,
            ["Medications:RemindersEnabled"] = enabled.ToString()
        }).Build();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void EmptyPreservesReservedPair(string? ids)
    {
        var config = Config(ids);
        Assert.True(AppEnabledForUser(config, UserId, PatientId));
        Assert.False(AppEnabledForUser(config, UserId, Guid.NewGuid()));
        Assert.False(AppEnabledForUser(config, Guid.NewGuid(), PatientId));
    }

    [Fact]
    public void ExplicitListIsScopedAndDoesNotEnableTheModule()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var ids = $" {first}, {second}, ,bad,{first},{Guid.Empty}";
        Assert.Equal(new[] { first, second }, DemoUserIds(Config(ids)));
        Assert.True(AppEnabledForUser(Config(ids), first));
        Assert.True(AppEnabledForUser(Config(ids), second, Guid.NewGuid()));
        Assert.False(AppEnabledForUser(Config(ids), UserId));
        Assert.False(AppEnabledForUser(Config(ids), Guid.NewGuid()));
        Assert.False(AppEnabledForUser(Config("bad"), UserId));
        Assert.False(AppEnabledForUser(Config(ids, false), first));
        Assert.True(AppEnabledForUser(Config(ids, false, true), Guid.NewGuid()));
    }
}
