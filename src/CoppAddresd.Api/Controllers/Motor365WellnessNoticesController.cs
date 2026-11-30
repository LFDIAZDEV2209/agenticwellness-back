using CoppAddresd.Api.Configuration;
using CoppAddresd.Application.Features.Motor365;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

[ApiController]
[Authorize(Policy = Motor365Api.People)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/v1/wellness/motor365/notices")]
public sealed class Motor365WellnessNoticesController(Motor365ContentPublication publication) : ControllerBase
{
    [HttpGet]
    public Task<MotorLegalNotices> Get(CancellationToken ct) => publication.ReadLegalNoticesAsync(ct);
}
