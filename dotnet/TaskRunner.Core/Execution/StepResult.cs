using System.Text.Json;

namespace TaskRunner.Core.Execution;

public enum StepStatus
{
    Succeeded,
    Failed,
    TimedOut,

    /// <summary>Not run because a step it depends on failed.</summary>
    Skipped,

    /// <summary>Dry run: would have run.</summary>
    Planned,
}

/// <summary>What a runner reports for one attempt.</summary>
public sealed record StepOutcome(int ExitCode, string Output);

public sealed record StepResult
{
    public required string StepId { get; init; }
    public StepStatus Status { get; init; }
    public int Attempts { get; init; }
    public int? ExitCode { get; init; }
    public DateTime StartedAt { get; init; }
    public TimeSpan Duration { get; init; }

    /// <summary>Last lines of output, for the log.</summary>
    public string OutputTail { get; init; } = "";

    /// <summary>The step's last output line if it was a JSON object (autokit prints one).</summary>
    public JsonElement? Summary { get; init; }

    public string? Error { get; init; }

    public bool Ok => Status is StepStatus.Succeeded or StepStatus.Planned;

    internal static JsonElement? ParseSummary(string output)
    {
        var last = output.TrimEnd().Split('\n').LastOrDefault()?.Trim();
        if (last is null || !last.StartsWith('{')) return null;
        try
        {
            using var doc = JsonDocument.Parse(last);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string Tail(string output, int lines = 15)
    {
        var all = output.TrimEnd().Split('\n');
        return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines))).TrimEnd();
    }
}

public sealed record JobResult(string Job, string RunId, DateTime StartedAt, TimeSpan Duration, IReadOnlyList<StepResult> Steps)
{
    public bool Succeeded => Failed == 0 && Skipped == 0;
    public int Failed => Steps.Count(s => s.Status is StepStatus.Failed or StepStatus.TimedOut);
    public int Skipped => Steps.Count(s => s.Status == StepStatus.Skipped);
}
