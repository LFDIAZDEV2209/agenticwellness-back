using CoppAddresd.Telemedicine.Application.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace CoppAddresd.Telemedicine.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/telemedicine/capabilities")]
public sealed class TelemedicineCapabilitiesController(IOptionsMonitor<TelemedicineOptions> options)
    : ControllerBase
{
    /// <summary>
    /// Configuración de ingreso por entorno, distinta de los permisos del usuario
    /// y de la disponibilidad de las citas existentes.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(TelemedicineCapabilitiesResponse), StatusCodes.Status200OK)]
    public ActionResult<TelemedicineCapabilitiesResponse> Get()
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(new TelemedicineCapabilitiesResponse(options.CurrentValue.AppointmentIntakeEnabled));
    }
}

public sealed record TelemedicineCapabilitiesResponse(bool AppointmentIntakeEnabled);
