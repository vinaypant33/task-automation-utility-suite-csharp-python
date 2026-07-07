using System.Collections.Concurrent;
using TaskRunner.Core.Execution;
using TaskRunner.Core.Jobs;
using static TaskRunner.Tests.JobTests;

namespace TaskRunner.Tests;

/// <summary>Scripted runner: each step id maps to a queue of exit codes; "hang" waits for cancellation.</summary>
internal sealed class FakeRunner : IStepRunner
{
    private readonly ConcurrentDictionary<string, Queue<object>> _script = new();
    private int _running;

    public ConcurrentQueue<string> Calls { get; } = new();
    public int MaxConcurrent { get; private set; }

    public FakeRunner Script(string id, params object[] outcomes)
    {
        _script[id] = new Queue<object>(outcomes);
        return this;
    }

    public async Task<StepOutcome> RunAsync(StepDefinition step, string workingDirectory, CancellationToken cancel)
    {
        Calls.Enqueue(step.Id);
        var now = Interlocked.Increment(ref _running);
        lock (this) MaxConcurrent = Math.Max(MaxConcurrent, now);
        try
        {
            await Task.Delay(20, cancel);
            var next = _script.TryGetValue(step.Id, out var q) && q.Count > 0 ? q.Dequeue() : 0;
            if (next is "hang") await Task.Delay(Timeout.Infinite, cancel);
            return new StepOutcome((int)next, $"running {step.Id}\n{{\"step\": \"{step.Id}\"}}");
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }
}

public class ExecutorTests
{
    private static JobExecutor Executor(FakeRunner runner, List<TimeSpan>? delays = null) =>
        new(runner, runner, (d, _) =>
        {
            delays?.Add(d);
            return Task.CompletedTask;
        });

    [Fact]
    public async Task Runs_everything_in_dependency_order_and_parses_summaries()
    {
        var runner = new FakeRunner();
        var job = Job(Step("a"), Step("b", "a"), Step("c", "b"));
        var result = await Executor(runner).RunAsync(job);

        Assert.True(result.Succeeded);
        Assert.Equal(new[] { "a", "b", "c" }, runner.Calls);
        Assert.Equal("b", result.Steps[1].Summary!.Value.GetProperty("step").GetString());
    }

    [Fact]
    public async Task Failure_skips_downstream_but_not_independent_branches()
    {
        var runner = new FakeRunner().Script("a", 1);
        var job = Job(Step("a"), Step("b", "a"), Step("c", "b"), Step("x"), Step("y", "x"));
        var result = await Executor(runner).RunAsync(job);

        var status = result.Steps.ToDictionary(s => s.StepId, s => s.Status);
        Assert.Equal(StepStatus.Failed, status["a"]);
        Assert.Equal(StepStatus.Skipped, status["b"]);
        Assert.Equal(StepStatus.Skipped, status["c"]);
        Assert.Equal(StepStatus.Succeeded, status["y"]);
        Assert.Equal(1, result.Failed);
        Assert.Equal(2, result.Skipped);
        Assert.Contains("'a'", result.Steps[1].Error);
    }

    [Fact]
    public async Task Continue_on_error_lets_dependents_run()
    {
        var runner = new FakeRunner().Script("a", 3);
        var a = Step("a");
        a.ContinueOnError = true;
        var result = await Executor(runner).RunAsync(Job(a, Step("b", "a")));
        Assert.Equal(StepStatus.Succeeded, result.Steps[1].Status);
        Assert.False(result.Succeeded); // the failure is still reported
    }

    [Fact]
    public async Task Retries_back_off_exponentially_and_can_recover()
    {
        var runner = new FakeRunner().Script("a", 1, 1, 0);
        var a = Step("a");
        a.Retries = 3;
        a.RetryDelaySeconds = 2;
        var delays = new List<TimeSpan>();
        var result = await Executor(runner, delays).RunAsync(Job(a));

        Assert.Equal(StepStatus.Succeeded, result.Steps[0].Status);
        Assert.Equal(3, result.Steps[0].Attempts);
        Assert.Equal(new[] { 2.0, 4.0 }, delays.Select(d => d.TotalSeconds));
    }

    [Fact]
    public async Task Hanging_step_times_out()
    {
        var runner = new FakeRunner().Script("a", "hang");
        var a = Step("a");
        a.TimeoutSeconds = 0.3;
        var result = await Executor(runner).RunAsync(Job(a, Step("b", "a")));
        Assert.Equal(StepStatus.TimedOut, result.Steps[0].Status);
        Assert.Equal(StepStatus.Skipped, result.Steps[1].Status);
    }

    [Fact]
    public async Task Parallelism_is_capped()
    {
        var runner = new FakeRunner();
        var job = Job(Enumerable.Range(1, 8).Select(i => Step($"s{i}")).ToArray());
        job.MaxParallel = 3;
        await Executor(runner).RunAsync(job);
        Assert.Equal(3, runner.MaxConcurrent);
    }

    [Fact]
    public async Task Dry_run_runs_nothing()
    {
        var runner = new FakeRunner();
        var result = await Executor(runner).RunAsync(Job(Step("a"), Step("b", "a")), dryRun: true);
        Assert.Empty(runner.Calls);
        Assert.All(result.Steps, s => Assert.Equal(StepStatus.Planned, s.Status));
    }

    [Fact]
    public async Task Real_process_runner_captures_exit_code_and_output()
    {
        var ok = new StepDefinition { Id = "v", Run = "dotnet --version" };
        var outcome = await new ProcessStepRunner().RunAsync(ok, Directory.GetCurrentDirectory(), CancellationToken.None);
        Assert.Equal(0, outcome.ExitCode);
        Assert.Matches(@"\d+\.\d+", outcome.Output);

        var missing = new StepDefinition { Id = "m", Run = "no-such-program-xyz" };
        Assert.Equal(127, (await new ProcessStepRunner().RunAsync(missing, ".", CancellationToken.None)).ExitCode);
    }

    [Theory]
    [InlineData("python -m autokit x", new[] { "python", "-m", "autokit", "x" })]
    [InlineData("tool \"a b\"  c", new[] { "tool", "a b", "c" })]
    [InlineData("tool \"\"", new[] { "tool", "" })]
    public void Command_lines_split_on_unquoted_spaces(string line, string[] expected) =>
        Assert.Equal(expected, ProcessStepRunner.SplitCommandLine(line));
}
