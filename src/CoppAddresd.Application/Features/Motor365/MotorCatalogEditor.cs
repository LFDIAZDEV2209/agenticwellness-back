using System.Text.Json;
using System.Text.RegularExpressions;
using CoppAddresd.Domain.Wellness365;

namespace CoppAddresd.Application.Features.Motor365;

public sealed record MotorCatalogFood(WellnessFood Nutrition, string? AlternativeFor = null);
public sealed record MotorCatalogExercise(WellnessExerciseEntry Exercise, string? Pattern, int UnlockWeek,
    int? DurationMinutes, string? Contraindications, Guid? MediaId = null);
public sealed record MotorCatalogContent(MotorCatalogFood? Food = null, MotorCatalogExercise? Exercise = null);
public sealed record MotorCatalogUpdate(int ExpectedVersion, MotorCatalogContent Content);
public sealed record MotorCatalogView(string Kind, string Code, int Version, DateTimeOffset UpdatedAt, MotorCatalogContent Content);
public sealed record MotorCatalogPage(IReadOnlyList<MotorCatalogView> Items, string? Next);
public sealed record MotorCatalogImpact(int EvaluatedDays, int ChangedDays, int DaysUsingItem, int? FirstChangedDay);

public interface IMotorCatalogStore
{
    Task<IReadOnlyList<MotorCatalogItem>> ListAsync(string kind, string? after, int limit, CancellationToken ct);
    Task<IReadOnlyList<MotorCatalogItem>> ReadSeededAsync(string kind, string[] codes, CancellationToken ct);
    Task<MotorCatalogItem?> FindAsync(string kind, string code, bool tracked, CancellationToken ct);
    Task<bool> IsReferencedAsync(string kind, string code, CancellationToken ct);
    Task<bool> MediaExistsAsync(Guid id, CancellationToken ct);
    void Add(MotorCatalogItem row);
    void Remove(MotorCatalogItem row);
}

public sealed partial class MotorCatalogEditor(IMotorCatalogStore items, IMotor365Store transactions, TimeProvider clock)
{
    public async Task<MotorCatalogPage> ListAsync(string kind, string? after, int limit, CancellationToken ct)
    {
        ValidateKind(kind);
        if (after is not null) ValidateCode(after);
        if (limit is < 1 or > 100) throw Invalid();
        var rows = await items.ListAsync(kind, after, limit + 1, ct);
        return new(rows.Take(limit).Select(View).ToArray(), rows.Count > limit ? rows[limit - 1].Code : null);
    }

    public async Task<MotorCatalogView> GetAsync(string kind, string code, CancellationToken ct) =>
        View(await FindAsync(kind, code, false, ct));

    public Task<MotorCatalogView> CreateAsync(string kind, string code, MotorCatalogContent content, CancellationToken ct) =>
        transactions.InTransactionAsync(true, async token =>
        {
            await ValidateAsync(kind, code, content, token);
            if (IsReference(kind, code) || await items.FindAsync(kind, code, false, token) is not null)
                throw new MotorException("catalog_duplicate");
            var row = new MotorCatalogItem
            {
                Kind = kind, Code = code, ContentJson = Serialize(content), MediaId = content.Exercise?.MediaId,
                UpdatedAt = clock.GetUtcNow(),
            };
            items.Add(row);
            return View(row);
        }, ct);

    public Task<MotorCatalogView> UpdateAsync(string kind, string code, MotorCatalogUpdate input, CancellationToken ct) =>
        transactions.InTransactionAsync(true, async token =>
        {
            var row = await FindAsync(kind, code, true, token);
            CheckVersion(row, input.ExpectedVersion);
            await ValidateAsync(kind, code, input.Content, token);
            var json = Serialize(input.Content);
            var previous = Deserialize(row.ContentJson);
            if (previous.Food?.AlternativeFor != input.Content.Food?.AlternativeFor ||
                previous.Exercise?.Exercise.SlotOf != input.Content.Exercise?.Exercise.SlotOf)
                throw Invalid();
            if (JsonElement.DeepEquals(
                JsonSerializer.Deserialize<JsonElement>(row.ContentJson), JsonSerializer.Deserialize<JsonElement>(json)))
                return View(row);
            row.Version = checked(row.Version + 1);
            row.ContentJson = json;
            row.MediaId = input.Content.Exercise?.MediaId;
            row.UpdatedAt = clock.GetUtcNow();
            return View(row);
        }, ct);

    public Task<bool> DeleteAsync(string kind, string code, int expectedVersion, CancellationToken ct) =>
        transactions.InTransactionAsync(true, async token =>
        {
            var row = await FindAsync(kind, code, true, token);
            CheckVersion(row, expectedVersion);
            if (IsReference(kind, code) || await items.IsReferencedAsync(kind, code, token))
                throw new MotorException("catalog_referenced");
            items.Remove(row);
            return true;
        }, ct);

    public async Task<MotorCatalogImpact> PreviewAsync(string kind, string code, MotorCatalogContent content, CancellationToken ct)
    {
        await ValidateAsync(kind, code, content, ct);
        var patch = Apply(kind, code, content, MotorContentBundles.Baseline(kind));
        var baseline = new WellnessProfile(WellnessSex.Female, 40, 168, 82, 90, 72, 1, WellnessGoal.LoseWeight, 1, 154);
        var candidate = kind == MotorContentBundles.Food
            ? baseline with { FoodCatalog = JsonSerializer.Deserialize<WellnessFoodCatalog>(patch, JsonSerializerOptions.Web) }
            : baseline with { ExerciseCatalog = JsonSerializer.Deserialize<WellnessExerciseCatalog>(patch, JsonSerializerOptions.Web) };
        var before = WellnessEngine.EvaluateRecordedTimeline(baseline, ct, includeProjections: true);
        var after = WellnessEngine.EvaluateRecordedTimeline(candidate, ct, includeProjections: true);
        int changed = 0, used = 0;
        int? first = null;
        foreach (var (previous, next) in before.Days.Zip(after.Days))
        {
            ct.ThrowIfCancellationRequested();
            var oldDay = Project(baseline, previous);
            var newDay = Project(candidate, next);
            var usesItem = newDay is MotorMealPlanDto meal
                ? meal.Meals.SelectMany(m => m.Options).SelectMany(o => o.Items).Any(i => i.Food == code)
                : next.Exercise.Items.Any(i => i.Id == code);
            if (usesItem) used++;
            if (!JsonSerializer.SerializeToUtf8Bytes(oldDay).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(newDay)))
            {
                changed++;
                first ??= next.Day;
            }
        }
        return new(before.Days.Count, changed, used, first);

        object? Project(WellnessProfile profile, WellnessDay day) => kind == MotorContentBundles.Food
            ? MotorProjection.MealPlan(profile, day)
            : MotorProjection.ExerciseSession(day, profile.ExerciseCatalog);
    }

    private async Task ValidateAsync(string kind, string code, MotorCatalogContent? content, CancellationToken ct)
    {
        ValidateKind(kind);
        ValidateCode(code);
        if (kind == MotorContentBundles.Food)
        {
            if (content?.Food?.Nutrition is null || content.Exercise is not null) throw Invalid();
            if (!IsReference(kind, code) && content.Food.AlternativeFor is null) throw Invalid();
            if (IsReference(kind, code) && content.Food.AlternativeFor is not null) throw Invalid();
        }
        else
        {
            if (content?.Exercise?.Exercise is not { } entry || content.Food is not null) throw Invalid();
            var exercise = content.Exercise;
            var slot = entry.SlotOf ?? code;
            if (!WellnessExercise.Catalog.ContainsKey(slot) || exercise.UnlockWeek != WellnessExercise.UnlockWeek(slot) ||
                exercise.DurationMinutes is < 1 or > 120 || exercise.Pattern?.Length > 80 || exercise.Contraindications?.Length > 1600 ||
                !IsReference(kind, code) && (string.IsNullOrWhiteSpace(exercise.Pattern) || exercise.DurationMinutes is null))
                throw Invalid();
            if (exercise.MediaId is { } id && !await items.MediaExistsAsync(id, ct)) throw Invalid();
        }
        _ = Apply(kind, code, content, MotorContentBundles.Baseline(kind));
    }

    internal static string Apply(string kind, string code, MotorCatalogContent content, JsonElement current)
    {
        if (content.Food is { } food)
        {
            var foods = new Dictionary<string, WellnessFood> { [code] = food.Nutrition };
            if (food.AlternativeFor is not { } source)
                return MotorContentBundles.Apply(kind, current, JsonSerializer.SerializeToElement(new { foods }, JsonSerializerOptions.Web));

            var catalog = current.Deserialize<WellnessFoodCatalog>(JsonSerializerOptions.Web)!;
            var options = catalog.Alternatives.GetValueOrDefault(source) ?? [];
            var alternatives = new Dictionary<string, string[]>
            {
                [source] = options.Contains(code, StringComparer.Ordinal) ? options : [.. options, code],
            };
            return MotorContentBundles.Apply(kind, current, JsonSerializer.SerializeToElement(new { foods, alternatives }, JsonSerializerOptions.Web));
        }

        var exercises = new Dictionary<string, WellnessExerciseEntry> { [code] = content.Exercise!.Exercise };
        return MotorContentBundles.Apply(kind, current, JsonSerializer.SerializeToElement(new { exercises }, JsonSerializerOptions.Web));
    }

    private async Task<MotorCatalogItem> FindAsync(string kind, string code, bool tracked, CancellationToken ct)
    {
        ValidateKind(kind);
        ValidateCode(code);
        return await items.FindAsync(kind, code, tracked, ct) ?? throw new MotorException("catalog_not_found");
    }

    internal static bool IsReference(string kind, string code) => kind == MotorContentBundles.Food
        ? WellnessNutrition.Catalog.ContainsKey(code) : WellnessExercise.Catalog.ContainsKey(code);

    internal static string Serialize(MotorCatalogContent value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);
    internal static MotorCatalogContent Deserialize(string json) => JsonSerializer.Deserialize<MotorCatalogContent>(json, JsonSerializerOptions.Web)!;
    private static MotorCatalogView View(MotorCatalogItem row) => new(row.Kind, row.Code, row.Version, row.UpdatedAt, Deserialize(row.ContentJson));

    private static void CheckVersion(MotorCatalogItem row, int expected)
    {
        if (row.Version != expected) throw new MotorException("version_conflict");
    }

    private static void ValidateKind(string kind)
    {
        if (kind is not (MotorContentBundles.Food or MotorContentBundles.Exercise)) throw new MotorException("catalog_not_found");
    }

    private static void ValidateCode(string code)
    {
        if (!CodePattern().IsMatch(code)) throw Invalid();
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_-]{0,59}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    private static MotorException Invalid() => new("invalid_parameters");
}
