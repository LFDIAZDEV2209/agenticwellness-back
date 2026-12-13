using CoppAddresd.Api.Authorization;
using CoppAddresd.Application.Features.Medications;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

public sealed partial class MedicationControlController
{
    [HttpPost("medications/patients/{patientId:guid}/prn")]
    [RequireContextPermission("Medications.Manage")]
    public async Task<ActionResult<PrnDto>> PrescribePrn(Guid patientId, CreatePrnRequest request,
        [FromServices] IMedicationControlStore store, CancellationToken ct)
    {
        await StaffAsync(patientId, "Medications.Manage", ct);
        return Ok(await store.CreatePrnAsync(patientId, ActorId, request, ct));
    }

    [HttpGet("medications/patients/{patientId:guid}/prn")]
    [RequireContextPermission("Medications.View")]
    public async Task<ActionResult<IReadOnlyList<PrnDto>>> PatientPrn(Guid patientId,
        [FromServices] IMedicationControlStore store, CancellationToken ct)
    {
        await StaffAsync(patientId, "Medications.View", ct);
        return Ok(await store.ListPrnAsync(patientId, ct));
    }

    [HttpGet("me/medications/prn")]
    public async Task<ActionResult<IReadOnlyList<PrnDto>>> SelfPrn(
        [FromServices] IMedicationControlStore store, CancellationToken ct)
        => Ok(await store.ListPrnAsync(await SelfAsync(ct), ct));

    [HttpPost("me/medications/prn/{id:guid}/intakes")]
    public async Task<ActionResult<PrnIntakeDto>> SelfPrnIntake(Guid id, RecordPrnRequest request,
        [FromServices] IMedicationControlStore store, CancellationToken ct)
        => Ok(await store.RecordPrnAsync(await SelfAsync(ct), ActorId, id, request, ct));

    [HttpGet("me/medications/prn/intakes")]
    public async Task<ActionResult<IReadOnlyList<PrnIntakeDto>>> SelfPrnHistory(
        [FromServices] IMedicationControlStore store, CancellationToken ct)
        => Ok(await store.PrnHistoryAsync(await SelfAsync(ct), ct));
}
