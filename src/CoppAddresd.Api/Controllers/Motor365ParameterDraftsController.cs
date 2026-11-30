using CoppAddresd.Api.Configuration;
using CoppAddresd.Application.Features.Motor365;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

[ApiController]
[Authorize(Policy = Motor365Api.ReadContentDrafts)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/v1/erp/motor365/parameters/drafts")]
public sealed class Motor365ParameterDraftsController(Motor365ContentPublication publication, IAuthorizationService authorization) : ControllerBase
{
    [HttpGet]
    public Task<ActionResult<IReadOnlyList<MotorDraftView>>> List(DateTimeOffset? before, CancellationToken ct) =>
        Run(async () => await publication.ListAsync(before, await HasSigningRoleAsync(), ct));

    [HttpGet("{id:guid}")]
    public Task<ActionResult<MotorDraftView>> Get(Guid id, CancellationToken ct) =>
        Run(async () => await publication.ReadAsync(id, await HasSigningRoleAsync(), ct));

    [HttpPost, Authorize(Policy = Motor365Api.ReadParameterHistory), RequestSizeLimit(8192)]
    public Task<ActionResult<MotorDraftView>> Stage(MotorParamsInput input, CancellationToken ct) =>
        Run(() => publication.StageAsync(input, ct));

    [HttpGet("/api/v1/erp/motor365/content/{kind}/current")]
    public Task<ActionResult<MotorContentVersion>> CurrentContent(string kind, CancellationToken ct) =>
        Run(() => publication.ReadContentVersionAsync(kind, null, ct));

    [HttpGet("/api/v1/erp/motor365/content/{kind}/versions/{version:int:min(1)}")]
    public Task<ActionResult<MotorContentVersion>> ContentVersion(string kind, int version, CancellationToken ct) =>
        Run(() => publication.ReadContentVersionAsync(kind, version, ct));

    [HttpPost("/api/v1/erp/motor365/content/{kind}/drafts"), Authorize(Policy = Motor365Api.ReadParameterHistory)]
    [RequestSizeLimit(262144)]
    public Task<ActionResult<MotorDraftView>> StageContent(string kind, MotorStageContent input, CancellationToken ct) =>
        Run(() => publication.StageContentAsync(kind, input, ct));

    [HttpPost("{id:guid}/approve"), Authorize(Policy = Motor365Api.ApproveContentDrafts), RequestSizeLimit(8192)]
    public Task<ActionResult<MotorDraftView>> Approve(Guid id, MotorApproveDraft input, CancellationToken ct) =>
        Run(() => publication.ApproveAsync(id, input, ct));

    [HttpPost("{id:guid}/publish"), Authorize(Policy = Motor365Api.ReadParameterHistory)]
    public Task<ActionResult<MotorDraftView>> Publish(Guid id, CancellationToken ct) =>
        Run(() => publication.PublishAsync(id, ct));

    [HttpPost("{id:guid}/revoke"), RequestSizeLimit(4096)]
    public Task<ActionResult<MotorDraftView>> Revoke(Guid id, MotorRevokeDraft input, CancellationToken ct) =>
        Run(async () => await publication.RevokeAsync(id, input,
            (await authorization.AuthorizeAsync(User, Motor365Api.WriteParams)).Succeeded, ct));

    private async Task<bool> HasSigningRoleAsync() =>
        (await authorization.AuthorizeAsync(User, Motor365Api.ApproveContentDrafts)).Succeeded;

    private async Task<ActionResult<T>> Run<T>(Func<Task<T>> action)
    {
        try { return Ok(await action()); }
        catch (MotorException ex)
        {
            switch (ex.Code)
            {
                case "draft_not_found": return NotFound();
                case "forbidden": return Forbid();
                case "version_conflict":
                case "content_review_required": return Conflict(new { error = ex.Code });
                case "invalid_parameters": return UnprocessableEntity(new { error = ex.Code });
                case "service_unavailable": return StatusCode(503);
                default: throw;
            }
        }
    }
}
