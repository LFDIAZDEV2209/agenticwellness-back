using System.Diagnostics;
using System.Security.Claims;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Infrastructure.Cache;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace CoppAddresd.IntegrationTests;

public sealed partial class NutritionPlanWorkflowTests
{
    [NutritionPostgresFact]
    public async Task VitaPilot_ButtonAndVoiceRace_ReturnOneReceipt()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        var owner = patient.UserId!.Value;
        await VitaAMetricAsync(db, "weight", "kg", "kg", "body_comp");
        await using var host = await VitaAHostAsync(captureEnabled: true);
        using var client = VitaAClient(host);
        var input = WeightCapture("race");
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        _ = services.GetRequiredService<IRequestHandler<ProposeVitaCaptureCommand, VitaCaptureProposalDto>>();
        var proposal = await ProposeCaptureAsync(client, owner, input);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vita:InternalEnabled"] = "true", ["Vita:CaptureEnabled"] = "true", ["Vita:PilotEnabled"] = "true"
        }).Build();
        var controller = new VitaController(services.GetRequiredService<ISender>(), configuration)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = services,
                    User = new ClaimsPrincipal(new ClaimsIdentity([
                        new Claim("aud", "app"), new Claim(ClaimTypes.NameIdentifier, owner.ToString())
                    ], "test"))
                }
            }
        };
        var lookup = new VitaReceiptLookup(proposal.Token);
        Assert.IsType<NoContentResult>((await controller.Receipt(lookup, default)).Result);
        var voice = ConfirmCaptureAsync(client, owner, input, proposal.Token);
        var button = controller.ConfirmCapture(new(proposal.Token, true), default);
        await Task.WhenAll(voice, button);
        Assert.Equal(await voice, Assert.IsType<OkObjectResult>((await button).Result).Value);
        Assert.Equal(await voice, Assert.IsType<OkObjectResult>((await controller.Receipt(lookup, default)).Result).Value);
        Assert.Equal(1, await db.VitaWriteReceipts.CountAsync());
        Assert.Equal(1, await db.ClinicalMeasurements.CountAsync());
    }
}

public sealed class VitaPilotValkeyTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed class ValkeyFactAttribute : FactAttribute
    {
        public ValkeyFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COP_TEST_VALKEY_CONNECTION")))
                Skip = "Requiere Valkey desechable.";
        }
    }

    [ValkeyFact]
    public async Task VitaPilot_ConcurrentPublication_WakesSubscriberOnce()
    {
        using var connection = await ConnectionMultiplexer.ConnectAsync(
            Environment.GetEnvironmentVariable("COP_TEST_VALKEY_CONNECTION")!);
        var store = new VitaPilotStore(connection, (_, s) => s, (_, s) => s);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var key = Guid.NewGuid().ToString("N");
        var initial = new PilotFrame(1, "home", []);
        Assert.True(await store.ReplaceAsync(key, null, initial, ct));
        var waiting = store.WaitAsync(key, initial.Revision, ct);
        var next = initial with { Revision = 2, Steps = [new("navigate", "prof")] };
        var timer = Stopwatch.StartNew();
        var writes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            store.ReplaceAsync(key, initial, next, ct)));
        Assert.Single(writes, x => x);
        await waiting;
        Assert.Equal(2, (await store.ReadAsync(key, ct))!.Revision);
        output.WriteLine($"Publicación concurrente hasta lectura en Valkey: {timer.ElapsedMilliseconds} ms");
        await store.WaitAsync(key, initial.Revision, ct);
    }
}
