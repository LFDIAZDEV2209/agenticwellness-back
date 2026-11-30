using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CoppAddresd.Application.Features.Agents;
using Microsoft.Extensions.Logging;

namespace CoppAddresd.Infrastructure.Services;

public sealed partial class AgentExecutionsQueryService
{
    public async Task<AgentExecutionsAuditPageDto> ListAuditAsync(
        ListAgentExecutionsAuditQuery query,
        CancellationToken ct)
    {
        var hmacKey = GetAuditHmacKey();
        var options = new AgentExecutionQueryOptions
        {
            AgentTypeId = query.AgentTypeId,
            Status = query.Status,
            FromDate = query.FromDate,
            ToDate = query.ToDate,
            Limit = query.Limit,
            Offset = query.Offset,
        };
        var endpoint = $"{settings.Value.ExecutionsEndpoint}?{options.ToQueryString()}";
        var page = await FetchAuditAsync<AuditPageJson>(endpoint, allowNotFound: false, ct);
        if (page?.Items is null || page.Items.Count > query.Limit)
            throw new AgentExecutionAuditUnavailableException();

        return new AgentExecutionsAuditPageDto(
            page.Total,
            query.Limit,
            query.Offset,
            page.Items.Select(item => ToAuditDto(item, hmacKey)).ToList());
    }

    public async Task<AgentExecutionAuditDto?> GetAuditAsync(Guid executionId, CancellationToken ct)
    {
        var hmacKey = GetAuditHmacKey();
        var endpoint = $"{settings.Value.ExecutionsEndpoint}/{executionId:D}";
        var item = await FetchAuditAsync<AuditExecutionJson>(endpoint, allowNotFound: true, ct);
        if (item is null)
            return null;
        if (item.Id != executionId)
            throw new AgentExecutionAuditUnavailableException();

        return ToAuditDto(item, hmacKey);
    }

    private byte[] GetAuditHmacKey()
    {
        var configuredKey = settings.Value.ExecutionAuditHmacKey;
        var key = new byte[32];
        if (string.IsNullOrWhiteSpace(configuredKey)
            || !Convert.TryFromBase64String(configuredKey, key, out var bytesWritten)
            || bytesWritten != key.Length)
        {
            logger.LogWarning("La auditoría de ejecuciones no tiene una clave HMAC válida");
            throw new AgentExecutionAuditUnavailableException();
        }

        return key;
    }

    private async Task<T?> FetchAuditAsync<T>(string endpoint, bool allowNotFound, CancellationToken ct) where T : class
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            AddInternalKeyHeader(request);
            using var response = await httpClient.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                return null;
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(JsonOpts, ct)
                    ?? throw new AgentExecutionAuditUnavailableException();
            }

            logger.LogWarning("Consulta de auditoría de ejecuciones rechazada por AI Service: {Status}", response.StatusCode);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            logger.LogWarning("Falló la consulta de auditoría de ejecuciones al AI Service");
        }

        throw new AgentExecutionAuditUnavailableException();
    }

    private static AgentExecutionAuditDto ToAuditDto(AuditExecutionJson? item, byte[] hmacKey)
    {
        if (item is null || item.Id == Guid.Empty)
            throw new AgentExecutionAuditUnavailableException();

        var agentTypeId = Guid.TryParse(item.AgentTypeId, out var typeId)
            ? typeId.ToString("D")
            : item.AgentTypeId == "base" ? "base" : null;
        var subjectPseudonym = string.IsNullOrWhiteSpace(item.UserId)
            ? null
            : "v1_" + Convert.ToHexStringLower(HMACSHA256.HashData(hmacKey, Encoding.UTF8.GetBytes(item.UserId)));

        return new AgentExecutionAuditDto(
            item.Id,
            agentTypeId,
            Guid.TryParse(item.VersionId, out var versionId) ? versionId : null,
            subjectPseudonym,
            item.Status is "completado" or "error" or "ejecutando" ? item.Status : "desconocido",
            item.LatencyMs,
            item.TokensIn,
            item.TokensOut,
            item.CreatedAt,
            item.EndedAt,
            item.FeedbackRating,
            item.BestEvaluation);
    }

    // El contrato de lectura ignora los campos libres de la respuesta de AI Service.
    private sealed class AuditPageJson
    {
        public int Total { get; init; }
        public List<AuditExecutionJson>? Items { get; init; }
    }

    private sealed class AuditExecutionJson
    {
        public Guid Id { get; init; }
        public string? AgentTypeId { get; init; }
        public string? VersionId { get; init; }
        public string? UserId { get; init; }
        public string? Status { get; init; }
        public int? LatencyMs { get; init; }
        public int? TokensIn { get; init; }
        public int? TokensOut { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? EndedAt { get; init; }
        public int? FeedbackRating { get; init; }
        public double? BestEvaluation { get; init; }
    }
}
