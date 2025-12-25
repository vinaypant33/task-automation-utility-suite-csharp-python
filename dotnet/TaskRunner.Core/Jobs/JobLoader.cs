using System.Text.Json;
using System.Text.RegularExpressions;

namespace TaskRunner.Core.Jobs;

public sealed class JobFileException(string message) : Exception(message);

/// <summary>Reads a job file, checks it, and expands ${variables}.</summary>
public static partial class JobLoader
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    [GeneratedRegex(@"\$\{([A-Za-z_][\w.]*)(?::([^}]+))?\}")]
    private static partial Regex Placeholder();

    public static JobDefinition Load(string path, IDictionary<string, string>? overrides = null, DateTime? now = null)
    {
        JobDefinition? job;
        try
        {
            job = JsonSerializer.Deserialize<JobDefinition>(File.ReadAllText(path), Json);
        }
        catch (JsonException ex)
        {
            throw new JobFileException($"{Path.GetFileName(path)}: invalid JSON ({ex.Message})");
        }
        if (job is null) throw new JobFileException($"{path} is empty.");
        if (overrides is not null)
            foreach (var (k, v) in overrides) job.Variables[k] = v;
        Expand(job, now ?? DateTime.Now);
        Validate(job);
        return job;
    }

    /// <summary>Checks ids, step kinds and dependencies; throws with every problem listed.</summary>
    public static void Validate(JobDefinition job)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(job.Name)) errors.Add("job has no name");
        if (job.Steps.Count == 0) errors.Add("job has no steps");
        if (job.MaxParallel < 1) errors.Add("maxParallel must be at least 1");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in job.Steps)
        {
            if (string.IsNullOrWhiteSpace(s.Id)) errors.Add("a step has no id");
            else if (!ids.Add(s.Id)) errors.Add($"step id '{s.Id}' is used twice");
            if ((s.Run is null) == (s.Task is null)) errors.Add($"step '{s.Id}' needs exactly one of 'run' or 'task'");
            if (s.Retries < 0 || s.TimeoutSeconds <= 0) errors.Add($"step '{s.Id}' has a negative retry count or no timeout");
        }
        foreach (var s in job.Steps)
            foreach (var d in s.DependsOn.Where(d => !ids.Contains(d)))
                errors.Add($"step '{s.Id}' depends on unknown step '{d}'");

        if (errors.Count == 0)
        {
            try { Planner.Layers(job); }
            catch (JobFileException ex) { errors.Add(ex.Message); }
        }
        if (errors.Count > 0) throw new JobFileException(string.Join(Environment.NewLine, errors));
    }

    /// <summary>
    /// ${name} uses job variables (which may refer to earlier variables), ${env:NAME} the
    /// environment, and ${now:yyyyMMdd} the run time in any .NET date format.
    /// </summary>
    public static string ExpandText(string text, IReadOnlyDictionary<string, string> vars, DateTime now) =>
        Placeholder().Replace(text, m =>
        {
            var key = m.Groups[1].Value;
            var arg = m.Groups[2].Success ? m.Groups[2].Value : null;
            return key switch
            {
                "now" => now.ToString(arg ?? "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                "env" when arg is not null => Environment.GetEnvironmentVariable(arg)
                                              ?? throw new JobFileException($"environment variable {arg} is not set"),
                _ when vars.TryGetValue(key, out var v) => v,
                _ => throw new JobFileException($"unknown variable ${{{key}}}"),
            };
        });

    private static void Expand(JobDefinition job, DateTime now)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in job.Variables) resolved[k] = ExpandText(v, resolved, now);
        job.Variables = resolved;
        foreach (var s in job.Steps)
        {
            if (s.Run is not null) s.Run = ExpandText(s.Run, resolved, now);
            if (s.WorkingDirectory is not null) s.WorkingDirectory = ExpandText(s.WorkingDirectory, resolved, now);
            s.With = s.With.ToDictionary(kv => kv.Key, kv => ExpandText(kv.Value, resolved, now));
        }
    }
}
