using System.Diagnostics;
using TaskRunner.Core.Jobs;

namespace TaskRunner.Core.Execution;

/// <summary>
/// Runs a job's steps as soon as their dependencies have succeeded, at most
/// MaxParallel at a time. A failed step skips everything downstream of it but
/// independent branches keep going. Failed and timed-out attempts are retried
/// with exponential backoff.
/// </summary>
public sealed class JobExecutor
{
    private readonly IStepRunner _processes;
    private readonly IStepRunner? _builtins;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public JobExecutor(IStepRunner processes, IStepRunner? builtins = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _processes = processes;
        _builtins = builtins;
        _delay = delay ?? Task.Delay;
    }

    public event Action<StepDefinition>? StepStarted;
    public event Action<StepResult>? StepFinished;

    public string BaseDirectory { get; init; } = Directory.GetCurrentDirectory();

    public async Task<JobResult> RunAsync(JobDefinition job, bool dryRun = false, CancellationToken cancel = default)
    {
        JobLoader.Validate(job);
        var started = DateTime.Now;
        var clock = Stopwatch.StartNew();
        var results = new Dictionary<string, StepResult>(StringComparer.OrdinalIgnoreCase);
        var running = new Dictionary<Task<StepResult>, StepDefinition>();
        var pending = job.Steps.ToList();

        while (pending.Count > 0 || running.Count > 0)
        {
            // Skip anything whose dependency failed (unless that step was allowed to fail).
            // Repeat until nothing changes: skipping b must also skip c that depends on b,
            // otherwise c looks "ready" below and runs.
            while (pending.FirstOrDefault(s => s.DependsOn.Any(d => results.TryGetValue(d, out var r) && Blocks(job, r))) is { } skip)
            {
                pending.Remove(skip);
                var blocked = skip.DependsOn.First(d => results.TryGetValue(d, out var r) && Blocks(job, r));
                Finish(results, new StepResult
                {
                    StepId = skip.Id, Status = StepStatus.Skipped, StartedAt = DateTime.Now,
                    Error = $"skipped because '{blocked}' did not succeed",
                });
            }

            foreach (var s in pending.Where(s => s.DependsOn.All(results.ContainsKey)).ToList())
            {
                if (running.Count >= job.MaxParallel) break;
                pending.Remove(s);
                StepStarted?.Invoke(s);
                running[dryRun ? Task.FromResult(Planned(s)) : RunWithRetries(s, cancel)] = s;
            }

            if (running.Count == 0) continue; // only skips happened this round
            var done = await Task.WhenAny(running.Keys);
            running.Remove(done);
            Finish(results, await done);
        }

        var ordered = job.Steps.Select(s => results[s.Id]).ToList();
        return new JobResult(job.Name, $"{started:yyyyMMdd-HHmmss}", started, clock.Elapsed, ordered);
    }

    private static bool Blocks(JobDefinition job, StepResult r)
    {
        if (r.Status == StepStatus.Skipped) return true;
        if (r.Ok) return false;
        return !job.Steps.First(s => s.Id.Equals(r.StepId, StringComparison.OrdinalIgnoreCase)).ContinueOnError;
    }

    private void Finish(Dictionary<string, StepResult> results, StepResult r)
    {
        results[r.StepId] = r;
        StepFinished?.Invoke(r);
    }

    private static StepResult Planned(StepDefinition s) =>
        new() { StepId = s.Id, Status = StepStatus.Planned, StartedAt = DateTime.Now };

    private async Task<StepResult> RunWithRetries(StepDefinition step, CancellationToken cancel)
    {
        var runner = step.IsBuiltin
            ? _builtins ?? throw new InvalidOperationException("no built-in task runner configured")
            : _processes;
        var workDir = Path.GetFullPath(step.WorkingDirectory ?? ".", BaseDirectory);
        var startedAt = DateTime.Now;
        var clock = Stopwatch.StartNew();
        StepOutcome? last = null;
        var status = StepStatus.Failed;
        string? error = null;
        var attempts = 0;

        for (var attempt = 1; attempt <= step.Retries + 1; attempt++)
        {
            attempts = attempt;
            if (attempt > 1)
                await _delay(TimeSpan.FromSeconds(step.RetryDelaySeconds * Math.Pow(2, attempt - 2)), cancel);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(step.TimeoutSeconds));
            try
            {
                last = await runner.RunAsync(step, workDir, timeout.Token);
                if (last.ExitCode == 0)
                {
                    status = StepStatus.Succeeded;
                    error = null;
                    break;
                }
                status = StepStatus.Failed;
                error = $"exit code {last.ExitCode}";
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                status = StepStatus.TimedOut;
                error = $"timed out after {step.TimeoutSeconds:0.#} s";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                status = StepStatus.Failed;
                error = ex.Message;
            }
        }

        var output = last?.Output ?? "";
        return new StepResult
        {
            StepId = step.Id,
            Status = status,
            Attempts = attempts,
            ExitCode = last?.ExitCode,
            StartedAt = startedAt,
            Duration = clock.Elapsed,
            OutputTail = StepResult.Tail(output),
            Summary = StepResult.ParseSummary(output),
            Error = error,
        };
    }
}
