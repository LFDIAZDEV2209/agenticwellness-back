using CoppAddresd.Application.Common;
using CoppAddresd.Application.Features.VitaProactive;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Application.Services.ProgramProgress;
using CoppAddresd.Domain.Entities.ProgramProgress;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace CoppAddresd.UnitTests.VitaProactive;

/// <summary>Los proactivos de Vita comparten el tope global de 6 de GamifiedNotificationService.</summary>
public sealed class VitaProactiveGlobalCapTests
{
    [Fact]
    public async Task Proactivos_registrados_cuentan_contra_el_tope_global_de_gamificacion()
    {
        var patient = Guid.NewGuid();
        var log = new List<AppNotification>();
        var repo = Substitute.For<INotificationLogRepository>();
        repo.GetContextAsync(patient, Arg.Any<CancellationToken>()).Returns(new NotificationContext(Guid.NewGuid(), "UTC"));
        repo.CountOnDayAsync(patient, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(_ => log.Count(n => n.PatientId == patient));
        repo.CountByTypeOnDayAsync(patient, Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(call => log.Count(n => n.Type == call.ArgAt<string>(1)));
        repo.When(r => r.AddAsync(Arg.Any<AppNotification>(), Arg.Any<CancellationToken>()))
            .Do(call => log.Add(call.Arg<AppNotification>()));

        // Seis proactivos de Vita del día (como los registra VitaProactiveJob).
        for (var i = 0; i < 6; i++)
            await repo.AddAsync(new AppNotification
            {
                Id = Guid.NewGuid(), PatientId = patient, Type = VitaProactiveJob.NotificationType,
                Title = "Vita", Message = "m", Priority = "normal", Channel = "chat", SentAt = DateTime.UtcNow,
            });

        var fcm = Substitute.For<IFcmClient>();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Program:Notifications:QuietHoursStart"] = "0", ["Program:Notifications:QuietHoursEnd"] = "0",
        }).Build();
        var service = new GamifiedNotificationService(repo, Substitute.For<IDeviceTokenRepository>(), fcm,
            configuration, NullLogger<GamifiedNotificationService>.Instance);

        await service.NotifyAsync(patient, "level_up", "Nivel", "Subiste de nivel", "high");

        Assert.Equal(6, log.Count);
        Assert.DoesNotContain(log, n => n.Type == "level_up");
        await fcm.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default);
    }
}
