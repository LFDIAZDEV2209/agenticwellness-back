using System.Text.Json;
using System.Text.Json.Serialization;
using CoppAddresd.Api.Configuration;
using CoppAddresd.Application.Features.Motor365;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

[ApiController]
[Authorize(Policy = Motor365Api.ReadParameterHistory)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/v1/erp/motor365/catalogs/{kind}/items")]
public sealed class MotorCatalogController(MotorCatalogEditor editor, MotorCatalogDrafts drafts) : ControllerBase
{
    private static readonly JsonSerializerOptions InputJson = new(JsonSerializerOptions.Web)
    {
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    [HttpGet]
    [EndpointSummary("Lista las fichas del catálogo por código.")]
    public Task<ActionResult<MotorCatalogPage>> List(string kind, CancellationToken ct, string? after = null, int limit = 20) =>
        Run<MotorCatalogPage>(async () => Ok(await editor.ListAsync(kind, after, limit, ct)));

    [HttpGet("{code}")]
    [EndpointSummary("Lee una ficha del catálogo.")]
    public Task<ActionResult<MotorCatalogView>> Get(string kind, string code, CancellationToken ct) =>
        Run<MotorCatalogView>(async () => Ok(await editor.GetAsync(kind, code, ct)));

    [HttpPost("{code}"), RequestSizeLimit(32768)]
    [EndpointSummary("Crea una ficha del catálogo.")]
    public Task<ActionResult<MotorCatalogView>> Create(string kind, string code, [FromBody] JsonElement input, CancellationToken ct) =>
        Run<MotorCatalogView>(async () => CreatedAtAction(nameof(Get), new { kind, code },
            await editor.CreateAsync(kind, code, Read<MotorCatalogContent>(input), ct)));

    [HttpPut("{code}"), RequestSizeLimit(32768)]
    [EndpointSummary("Actualiza una ficha del catálogo con control de versión.")]
    public Task<ActionResult<MotorCatalogView>> Update(string kind, string code, [FromBody] JsonElement input, CancellationToken ct) =>
        Run<MotorCatalogView>(async () => Ok(await editor.UpdateAsync(kind, code, Read<MotorCatalogUpdate>(input), ct)));

    [HttpDelete("{code}")]
    [EndpointSummary("Elimina una ficha del catálogo sin referencias.")]
    public Task<ActionResult<bool>> Delete(string kind, string code, int expectedVersion, CancellationToken ct) =>
        Run<bool>(async () =>
        {
            await editor.DeleteAsync(kind, code, expectedVersion, ct);
            return NoContent();
        });

    [HttpPost("{code}/preview"), RequestSizeLimit(32768)]
    [EndpointSummary("Simula el impacto de la ficha en un plan Motor 365.")]
    public Task<ActionResult<MotorCatalogImpact>> Preview(string kind, string code, [FromBody] JsonElement input, CancellationToken ct) =>
        Run<MotorCatalogImpact>(async () => Ok(await editor.PreviewAsync(kind, code, Read<MotorCatalogContent>(input), ct)));

    [HttpPost("{code}/drafts"), RequestSizeLimit(4096)]
    [EndpointSummary("Prepara la versión de una ficha para aprobación y publicación clínica.")]
    public Task<ActionResult<MotorDraftView>> Stage(string kind, string code, MotorCatalogStage input, CancellationToken ct) =>
        Run<MotorDraftView>(async () => Ok(await drafts.StageAsync(kind, code, input, ct)));

    private static T Read<T>(JsonElement input) => input.Deserialize<T>(InputJson) ?? throw new JsonException();

    private async Task<ActionResult<T>> Run<T>(Func<Task<ActionResult<T>>> execute)
    {
        try { return await execute(); }
        catch (JsonException) { return BadRequest(new { error = "invalid_parameters" }); }
        catch (MotorException ex) when (ex.Code is "catalog_not_found" or "draft_not_found" or "forbidden" or "invalid_parameters" or
            "catalog_duplicate" or "catalog_referenced" or "version_conflict" or "service_unavailable")
        {
            return ex.Code switch
            {
                "catalog_not_found" or "draft_not_found" => NotFound(),
                "forbidden" => Forbid(),
                "invalid_parameters" => BadRequest(new { error = ex.Code }),
                "catalog_duplicate" or "catalog_referenced" or "version_conflict" => Conflict(new { error = ex.Code }),
                "service_unavailable" => StatusCode(503),
                _ => StatusCode(503),
            };
        }
    }
}
