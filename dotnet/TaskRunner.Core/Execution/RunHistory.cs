using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaskRunner.Core.Execution;

public sealed record StepStats(string Job, string StepId, int Runs, int Succeeded, TimeSpan AverageDuration, DateTime? LastFailure)
{
    public double SuccessRate => Runs == 0 ? 0 : (double)Succeeded / Runs;
}

/// <summary>
/// Append-only run log (one JSON object per run per line). It answers
/// "did last night's job run, how long did it take, which step keeps failing?".
/// </summary>
public sealed class RunHistory(string path)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Path { get; } = path;

    public void Append(JobResult run)
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.AppendAllText(Path, JsonSerializer.Serialize(run, Json) + Environment.NewLine);
    }

    public IReadOnlyList<JobResult> Read()
    {
        if (!File.Exists(Path)) return Array.Empty<JobResult>();
        var runs = new List<JobResult>();
        foreach (var line in File.ReadLines(Path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonSerializer.Deserialize<JobResult>(line, Json) is { } r) runs.Add(r);
            }
            catch (JsonException)
            {
                // a partly written line from a crashed run: ignore it
            }
        }
        return runs;
    }

    public IReadOnlyList<StepStats> Stats() =>
        Read().SelectMany(r => r.Steps.Select(s => (r.Job, Step: s)))
            .Where(x => x.Step.Status != StepStatus.Planned)
            .GroupBy(x => (x.Job, x.Step.StepId))
            .Select(g => new StepStats(
                g.Key.Job, g.Key.StepId, g.Count(), g.Count(x => x.Step.Status == StepStatus.Succeeded),
                TimeSpan.FromMilliseconds(g.Average(x => x.Step.Duration.TotalMilliseconds)),
                g.Where(x => x.Step.Status is StepStatus.Failed or StepStatus.TimedOut)
                    .Select(x => (DateTime?)x.Step.StartedAt).DefaultIfEmpty(null).Max()))
            .OrderBy(s => s.Job).ThenBy(s => s.StepId)
            .ToList();
}
