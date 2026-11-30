using System.Collections.Frozen;
using System.Globalization;

namespace CoppAddresd.Domain.Wellness365;

public sealed record WellnessFood(
    string Es, string En, double Kcal, double Protein, double Carbs, double Fat,
    string Group, int UnitGrams, string UnitEs, string UnitEn)
{
    public double? FiberG { get; init; }
    public int? MaxGrams { get; init; }
    public bool? Vegetarian { get; init; }
    public bool? DairyFree { get; init; }
}

public static class WellnessNutrition
{
    private const double MenuTolerance = .08;

    private sealed record ReferenceData(Dictionary<string, WellnessFood> Foods, string[][][] Templates);
    private sealed record Slot(char Role, string[] Options, int? FixedGrams);
    private sealed class Portion(char role, string id, double grams)
    {
        internal char Role { get; } = role;
        internal string Id { get; } = id;
        internal double Grams { get; set; } = grams;
    }

    private static readonly Lazy<ReferenceData> Reference = new(() =>
        WellnessRules.ReadReference<ReferenceData>("food-and-templates.json"));
    private static readonly Lazy<Slot[][][]> Templates = new(() =>
        Reference.Value.Templates.Select(meal => meal.Select(template => template.Select(ParseSlot).ToArray())
            .ToArray()).ToArray());
    private static readonly Lazy<FrozenDictionary<string, WellnessFood>> FoodCatalog = new(() =>
        Reference.Value.Foods.ToFrozenDictionary(StringComparer.Ordinal));

    private static readonly Dictionary<string, int> GramCaps = new(StringComparer.Ordinal)
    {
        ["oats"] = 120, ["bread"] = 140, ["arepa"] = 240, ["oil"] = 20, ["alm"] = 50,
        ["pb"] = 40, ["chia"] = 40, ["avo"] = 140, ["egg"] = 250, ["queso"] = 120,
        ["yog"] = 400, ["tofu"] = 300
    };

    private static readonly (WellnessText Name, double Share)[] MealTypes =
    [
        (new("Desayuno", "Breakfast"), .25),
        (new("Almuerzo", "Lunch"), .35),
        (new("Merienda", "Snack"), .15),
        (new("Cena", "Dinner"), .25)
    ];

    public static IReadOnlyDictionary<string, WellnessFood> Catalog => FoodCatalog.Value;
    public static WellnessFoodCatalog ReferenceCatalog() => new(Catalog, new Dictionary<string, string[]>());

    public static WellnessFood Food(string id, WellnessProfile profile) =>
        (profile.FoodCatalog?.Foods ?? Catalog)[id];

    public static bool IsAllowed(string id, WellnessProfile profile)
    {
        var food = Food(id, profile);
        return Allowed(food, profile.Vegetarian, profile.LactoseFree);
    }

    private static bool Allowed(WellnessFood food, bool vegetarian, bool lactoseFree) =>
        !(vegetarian && (food.Group is "meat" or "fish" || food.Vegetarian == false) ||
          lactoseFree && (food.Group == "dairy" || food.DairyFree == false));

    public static bool SupportsDietaryTemplates(WellnessFoodCatalog catalog) =>
        Templates.Value.SelectMany(meal => meal).SelectMany(template => template)
            .All(slot => slot.Options.Any(id => catalog.Foods.TryGetValue(id, out var food) && Allowed(food, true, true)));

    public static WellnessMacros MacrosFor(string id, double grams, WellnessProfile? profile = null)
    {
        var food = profile is null ? Catalog[id] : Food(id, profile);
        return new(food.Kcal * grams / 100, food.Protein * grams / 100,
            food.Carbs * grams / 100, food.Fat * grams / 100);
    }

    private static double Cap(WellnessProfile profile, string id, int fallback) =>
        Food(id, profile).MaxGrams ?? GramCaps.GetValueOrDefault(id, fallback);

    private static IEnumerable<string> Options(WellnessProfile profile, Slot slot) =>
        slot.Options.SelectMany(id => (profile.FoodCatalog?.Alternatives.GetValueOrDefault(id) ?? []).Append(id));

    public static WellnessMenu BuildDay(WellnessProfile profile, WellnessMacros target, int day,
        IReadOnlyList<int>? swaps = null, bool simple = false) =>
        BuildMenu(profile, target, day, swaps, simple, lighterDinner: false);

    private static WellnessMenu BuildMenu(WellnessProfile profile, WellnessMacros target, int day,
        IReadOnlyList<int>? swaps, bool simple, bool lighterDinner)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(day, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(day, WellnessEngine.PlanLength);
        var portions = new Portion[MealTypes.Length][];
        var indices = new int[MealTypes.Length];
        for (var i = 0; i < portions.Length; i++)
        {
            var templates = Templates.Value[i];
            var swap = swaps is not null && i < swaps.Count ? swaps[i] : 0;
            var index = simple ? 0 : (int)((day + i * 2L + swap) % templates.Length);
            ArgumentOutOfRangeException.ThrowIfNegative(index, nameof(swaps));
            indices[i] = index;
            var share = MealShare(i, lighterDinner);
            portions[i] = BuildMeal(profile, templates[index],
                new(target.Kcal * share, target.Protein * share, target.Carbs * share, target.Fat * share));
        }

        var totals = Calculate(portions, profile);
        var adjustable = portions.SelectMany(x => x).Where(x => x.Role is 'C' or 'F').ToArray();
        for (var iteration = 0; iteration < 3; iteration++)
        {
            var missing = target.Kcal - totals.Sum(x => x.Kcal);
            if (Math.Abs(missing) < target.Kcal * .02) break;
            var adjustableCalories = adjustable.Sum(x => MacrosFor(x.Id, x.Grams, profile).Kcal);
            var factor = 1 + missing / Math.Max(adjustableCalories, 1);
            foreach (var item in adjustable)
            {
                var unit = Food(item.Id, profile).UnitGrams;
                item.Grams = Math.Min(Cap(profile, item.Id, 420),
                    Math.Max(unit != 0 ? unit : 5, item.Grams * factor));
                item.Grams = LimitConfiguredPortion(profile, item.Id,
                    unit != 0 ? RoundServing(item.Grams, unit) : WellnessRules.RoundTo(item.Grams, 5));
            }
            totals = Calculate(portions, profile);
        }

        var meals = portions.Select((meal, i) => new WellnessMeal(indices[i], MealTypes[i].Name,
            Array.AsReadOnly(meal.Select(x => new WellnessMealItem(x.Role, x.Id, x.Grams)).ToArray()),
            totals[i])).ToArray();
        var total = totals.Aggregate(WellnessMacros.Zero, (sum, next) => sum + next);
        return new(Array.AsReadOnly(meals), total, (total.Kcal - target.Kcal) / target.Kcal);
    }

    // La API mantiene las porciones de referencia cuando ya cumplen la tolerancia.
    public static WellnessMenu BuildPublishedDay(WellnessProfile profile, WellnessDay day,
        IReadOnlyList<int>? swaps = null)
    {
        var menu = BuildMenu(profile, day.Targets, day.Day, swaps, day.SimpleMenu, day.LighterDinner);
        if (!day.LighterDinner && Math.Abs(menu.Deviation) <= MenuTolerance) return menu;

        var meals = menu.Meals.Select((meal, i) =>
            FitEnergy(meal, day.Targets.Kcal * MealShare(i, day.LighterDinner), profile)).ToArray();
        var totals = meals.Aggregate(WellnessMacros.Zero, (sum, meal) => sum + meal.Totals);
        return new(meals, totals, (totals.Kcal - day.Targets.Kcal) / day.Targets.Kcal);
    }

    public static IReadOnlyList<WellnessMealOptions> BuildOptions(WellnessProfile profile, WellnessDay day, WellnessMenu menu) =>
        menu.Meals.Select((meal, index) =>
        {
            var templates = Templates.Value[index];
            var options = new List<WellnessMeal> { meal };
            var seen = new HashSet<string>(StringComparer.Ordinal) { Signature(meal) };
            for (var step = 1; step < templates.Length; step++)
            {
                var next = (meal.TemplateIndex + step) % templates.Length;
                var portions = BuildMeal(profile, templates[next], meal.Totals);
                var items = portions.Select(p => new WellnessMealItem(p.Role, p.Id, p.Grams)).ToArray();
                var candidate = FitEnergy(new(next, meal.Name, items, Sum(items, profile)), meal.Totals.Kcal, profile);
                var total = menu.Totals;
                var before = meal.Totals;
                var after = candidate.Totals;
                var kcal = total.Kcal - before.Kcal + after.Kcal;
                if (Math.Abs(kcal - day.Targets.Kcal) > day.Targets.Kcal * MenuTolerance ||
                    !Close(total.Kcal, kcal) ||
                    !Close(total.Protein, total.Protein - before.Protein + after.Protein) ||
                    !Close(total.Carbs, total.Carbs - before.Carbs + after.Carbs) ||
                    !Close(total.Fat, total.Fat - before.Fat + after.Fat) ||
                    !seen.Add(Signature(candidate))) continue;

                options.Add(candidate);
                if (day.SimpleMenu) break;
            }
            return new WellnessMealOptions(day.Targets.Kcal * MealShare(index, day.LighterDinner), options.AsReadOnly());
        }).ToArray();

    // Mueve cinco puntos de la cena al almuerzo sin reducir la meta diaria.
    private static double MealShare(int index, bool lighterDinner) =>
        lighterDinner ? index switch { 1 => .40, 3 => .20, _ => MealTypes[index].Share } : MealTypes[index].Share;

    private static bool Close(double before, double after) =>
        Math.Abs(before - after) <= Math.Min(before, after) * MenuTolerance;

    private static string Signature(WellnessMeal meal) =>
        string.Join(',', meal.Items.Select(item => item.FoodId).Order(StringComparer.Ordinal));

    private static WellnessMacros Sum(IEnumerable<WellnessMealItem> items, WellnessProfile profile) =>
        items.Aggregate(WellnessMacros.Zero, (sum, item) => sum + MacrosFor(item.FoodId, item.Grams, profile));

    private static WellnessMeal FitEnergy(WellnessMeal meal, double kcal, WellnessProfile profile)
    {
        var scale = kcal / Math.Max(meal.Totals.Kcal, 1);
        var items = meal.Items.Select(item => item with
        {
            Grams = LimitConfiguredPortion(profile, item.FoodId, Math.Max(.1, WellnessRules.RoundTo(item.Grams * scale, .1)))
        }).ToArray();
        return meal with { Items = items, Totals = Sum(items, profile) };
    }

    private static double LimitConfiguredPortion(WellnessProfile profile, string id, double grams) =>
        Math.Min(grams, Food(id, profile).MaxGrams ?? double.PositiveInfinity);

    private static WellnessMacros[] Calculate(Portion[][] portions, WellnessProfile profile) => portions.Select(meal =>
        meal.Aggregate(WellnessMacros.Zero, (sum, item) => sum + MacrosFor(item.Id, item.Grams, profile))).ToArray();

    private static Portion[] BuildMeal(WellnessProfile profile, Slot[] template, WellnessMacros target)
    {
        var items = template.Select(slot => new Portion(slot.Role,
            Options(profile, slot).First(id => IsAllowed(id, profile)),
            slot.FixedGrams ?? (slot.Role is 'P' or 'C' ? 120 : 8))).ToArray();

        for (var i = 0; i < 6; i++)
        foreach (var role in "PCF")
        {
            var item = Array.Find(items, x => x.Role == role);
            if (item is null) continue;
            var other = items.Sum(x => MacrosFor(x.Id, x.Grams, profile).For(role)) -
                        MacrosFor(item.Id, item.Grams, profile).For(role);
            var perGram = MacrosFor(item.Id, 1, profile).For(role);
            var desired = (target.For(role) - other) / Math.Max(perGram, .01);
            var (min, max) = role switch { 'P' => (30, 320), 'C' => (20, 420), _ => (3, 30) };
            item.Grams = Math.Min(Cap(profile, item.Id, max), Math.Max(min, desired));
        }

        foreach (var item in items)
        {
            var unit = Food(item.Id, profile).UnitGrams;
            item.Grams = LimitConfiguredPortion(profile, item.Id, unit != 0 && item.Role != 'X' ? RoundServing(item.Grams, unit) :
                item.Grams >= 60 ? WellnessRules.RoundTo(item.Grams, 5) : WellnessRules.Round(item.Grams));
        }
        return items;
    }

    private static double RoundServing(double grams, int unit) =>
        Math.Max(unit, WellnessRules.RoundTo(grams, unit >= 100 ? unit / 2d : unit));

    private static Slot ParseSlot(string text)
    {
        var parts = text.Split(':');
        return new(parts[0][0], parts[1].Split('>'),
            parts.Length == 3 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : null);
    }
}
