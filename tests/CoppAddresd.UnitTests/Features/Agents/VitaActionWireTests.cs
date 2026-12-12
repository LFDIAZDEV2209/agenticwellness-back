using System.Text.Json;
using CoppAddresd.Application.Features.Agents.Vita;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class VitaActionWireTests
{
    [Fact]
    public void ProposalSurvivesAiServiceSnakeCaseAndAppCamelCase()
    {
        const string input = """
            {"type":"capture_proposal","kind":"record_water","proposalId":"test-reference",
             "expiresAt":"2026-12-12T17:00:00Z","requiresAdditionalConfirmation":true,
             "campos":{"amountMl":250}}
            """;
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var action = JsonSerializer.Deserialize<VitaActionDto>(input, options);
        var mobile = JsonSerializer.SerializeToElement(action, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("test-reference", mobile.GetProperty("proposalId").GetString());
        Assert.True(mobile.GetProperty("requiresAdditionalConfirmation").GetBoolean());
        Assert.Equal(17, mobile.GetProperty("expiresAt").GetDateTimeOffset().Hour);
        Assert.Equal(250, mobile.GetProperty("campos").GetProperty("amountMl").GetInt32());
    }
}
