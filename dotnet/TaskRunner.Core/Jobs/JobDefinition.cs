using System.Text.Json.Serialization;

namespace TaskRunner.Core.Jobs;

/// <summary>A job file: named steps, the steps they depend on, and how to retry them.</summary>
public sealed class JobDefinition
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>Most steps running at the same time.</summary>
    public int MaxParallel { get; set; } = 2;

    /// <summary>Values substituted into step text as ${name}.</summary>
    public Dictionary<string, string> Variables { get; set; } = new();

    public List<StepDefinition> Steps { get; set; } = new();
}

public sealed class StepDefinition
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>Command line for an external process, e.g. "python -m autokit validate ...".</summary>
    public string? Run { get; set; }

    /// <summary>Name of a built-in task (hash-manifest, zip, cleanup) instead of <see cref="Run"/>.</summary>
    public string? Task { get; set; }

    /// <summary>Arguments for a built-in task.</summary>
    public Dictionary<string, string> With { get; set; } = new();

    public List<string> DependsOn { get; set; } = new();
    public string? WorkingDirectory { get; set; }

    /// <summary>Extra attempts after the first failure.</summary>
    public int Retries { get; set; }

    /// <summary>Wait before the first retry; doubles on each further retry.</summary>
    public double RetryDelaySeconds { get; set; } = 1;

    public double TimeoutSeconds { get; set; } = 300;

    /// <summary>A failure is recorded but dependents still run.</summary>
    public bool ContinueOnError { get; set; }

    [JsonIgnore]
    public bool IsBuiltin => Task is not null;
}
