namespace CoppAddresd.Application.Features.Motor365;

public sealed record MotorCatalogStage(int ExpectedVersion, int ExpectedContentVersion, string Reason);

/// <summary>Prepara una revisión del catálogo para la firma clínica del Motor 365.</summary>
public sealed class MotorCatalogDrafts(MotorCatalogEditor editor, MotorCatalogReference reference, Motor365ContentPublication publication)
{
    public Task<MotorDraftView> StageAsync(string kind, string code, MotorCatalogStage input, CancellationToken ct) =>
        publication.StageContentAsync(kind, input.ExpectedContentVersion, input.Reason, async (current, token) =>
        {
            var item = await editor.GetAsync(kind, code, token);
            if (item.Version != input.ExpectedVersion) throw new MotorException("version_conflict");
            var baseline = current.Version == 1 ? await reference.ReadAsync(kind, token) : current.Content;
            return MotorCatalogEditor.Apply(kind, code, item.Content, baseline);
        }, ct);
}
