using CoppAddresd.Api.Context;
using CoppAddresd.Application.Features.WellnessAssessments;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

[ApiController]
[Authorize(Policy = PatientPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/v1/me/wellness-assessments")]
public sealed class MyWellnessAssessmentsController(IMediator mediator, ICurrentContext current) : ControllerBase
{
    public const string PatientPolicy = "WellnessAssessmentsPatient";

    [HttpGet("next")]
    public async Task<ActionResult<AssessmentNext>> Next(CancellationToken ct, string language = "es", int limit = 3)
    {
        if (current.UserId is not { } userId) return Unauthorized();
        return Ok(await mediator.Send(new GetAssessmentNext(userId, language, limit), ct));
    }

    [HttpGet("progress")]
    public async Task<ActionResult<AssessmentProgress>> Progress(CancellationToken ct)
    {
        if (current.UserId is not { } userId) return Unauthorized();
        return Ok(await mediator.Send(new GetAssessmentProgress(userId), ct));
    }

    [HttpGet("results")]
    public async Task<ActionResult<AssessmentResults>> Results(CancellationToken ct, string language = "es", int? version = null)
    {
        if (current.UserId is not { } userId) return Unauthorized();
        return Ok(await mediator.Send(new GetAssessmentResults(userId, language, version), ct));
    }

    [HttpPut("answers/{questionId}")]
    public async Task<ActionResult<AssessmentAnswerReceipt>> Answer(string questionId, AssessmentAnswerInput input, CancellationToken ct)
    {
        if (current.UserId is not { } userId) return Unauthorized();
        var revision = await mediator.Send(new PutAssessmentAnswer(userId, questionId, input), ct);
        if (revision is null)
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "La respuesta no se puede aplicar.",
                detail: "Consulta el resultado vigente y revisa la revisión, el identificador o el origen de la respuesta.");
        return Ok(new AssessmentAnswerReceipt(revision.Value));
    }

    [HttpPut("pause")]
    public async Task<IActionResult> Pause(AssessmentPauseInput input, CancellationToken ct)
    {
        if (current.UserId is not { } userId) return Unauthorized();
        return await mediator.Send(new PutAssessmentPause(userId, input), ct) ? NoContent() : NotFound();
    }
}

public sealed record AssessmentAnswerReceipt(int Revision);
