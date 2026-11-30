using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using CoppAddresd.Domain.Wellness365;

if (args.Length > 2 ||
    (args.Length > 0 && (!int.TryParse(args[0], out var requestedPeople) || requestedPeople < 1)) ||
    (args.Length > 1 && (!int.TryParse(args[1], out var requestedWorkers) || requestedWorkers < 1)))
{
    Console.Error.WriteLine("Uso: Wellness365Load [personas>0] [trabajadores>0]");
    return 2;
}

var people = args.Length > 0 ? int.Parse(args[0]) : 1_000;
var workers = args.Length > 1 ? int.Parse(args[1]) : 1;
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

const int warmupPeople = 24;
for (var i = 0; i < warmupPeople; i++)
    RunPerson(i, cancellation.Token);

var durations = new double[people];
var total = Stopwatch.StartNew();
Parallel.For(0, people, new ParallelOptions
{
    MaxDegreeOfParallelism = workers,
    CancellationToken = cancellation.Token
}, i =>
{
    var start = Stopwatch.GetTimestamp();
    RunPerson(i, cancellation.Token);
    durations[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
});
total.Stop();

Array.Sort(durations);
Console.WriteLine(JsonSerializer.Serialize(new
{
    people,
    workers,
    warmupPeople,
    daysPerPerson = WellnessEngine.PlanLength,
    days = (long)people * WellnessEngine.PlanLength,
    engineReference = WellnessEngine.ReferenceVersion,
    p50PersonMs = Percentile(durations, .50),
    p95PersonMs = Percentile(durations, .95),
    p99PersonMs = Percentile(durations, .99),
    elapsedMs = total.Elapsed.TotalMilliseconds,
    peoplePerSecond = people / total.Elapsed.TotalSeconds,
    runtime = RuntimeInformation.FrameworkDescription,
    os = RuntimeInformation.OSDescription,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    logicalProcessors = Environment.ProcessorCount
}, new JsonSerializerOptions { WriteIndented = true }));
return 0;

static double Percentile(double[] sorted, double fraction) =>
    sorted[(int)Math.Ceiling(fraction * sorted.Length) - 1];

static void RunPerson(int index, CancellationToken ct)
{
    var sex = index % 2 == 0 ? WellnessSex.Female : WellnessSex.Male;
    var goal = (WellnessGoal)(index % 3);
    var weight = 70 + index % 30;
    var profile = new WellnessProfile(sex, 22 + index % 42, 156 + index % 30,
        weight, 80 + index % 20, goal == WellnessGoal.GainMuscle ? weight + 6 : weight - 7,
        1 + index % 4, goal, 1, (uint)index + 1)
    {
        Real = false,
        FitnessLevel = 1 + index % 3,
        Vegetarian = index % 7 == 0,
        LactoseFree = index % 5 == 0
    };

    var timeline = WellnessEngine.Simulate(profile, ct);
    if (timeline.Days.Count != WellnessEngine.PlanLength)
        throw new InvalidOperationException("La simulación devolvió un año incompleto.");
    foreach (var day in timeline.Days)
    {
        ct.ThrowIfCancellationRequested();
        if (WellnessEngine.PlanDay(profile, day).Menu.Meals.Count != 4)
            throw new InvalidOperationException("El menú devuelto está incompleto.");
    }
}
