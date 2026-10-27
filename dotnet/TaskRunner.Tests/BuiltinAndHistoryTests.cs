using System.IO.Compression;
using TaskRunner.Core.Builtins;
using TaskRunner.Core.Execution;
using TaskRunner.Core.Jobs;

namespace TaskRunner.Tests;

public sealed class BuiltinAndHistoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("taskrunner-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task<StepOutcome> Run(string task, Dictionary<string, string> with) =>
        await new BuiltinTaskRunner().RunAsync(new StepDefinition { Id = task, Task = task, With = with }, _dir, CancellationToken.None);

    private void Files()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "data", "sub"));
        File.WriteAllText(Path.Combine(_dir, "data", "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(_dir, "data", "sub", "b.csv"), "x,y\n1,2\n");
    }

    [Fact]
    public async Task Manifest_then_verify_detects_changes()
    {
        Files();
        var made = await Run("hash-manifest", new() { ["folder"] = "data", ["out"] = "manifest.csv" });
        Assert.Equal(0, made.ExitCode);
        var lines = File.ReadAllLines(Path.Combine(_dir, "manifest.csv"));
        Assert.Equal("a.txt,5,8ed3f6ad685b959ead7022518e1af76cd816f8e8ec7ccdda1ed4018e8f2223f8", lines[1]);
        Assert.Equal(3, lines.Length);

        Assert.Equal(0, (await Run("verify-manifest", new() { ["folder"] = "data", ["manifest"] = "manifest.csv" })).ExitCode);

        File.WriteAllText(Path.Combine(_dir, "data", "a.txt"), "changed");
        File.WriteAllText(Path.Combine(_dir, "data", "new.txt"), "n");
        var check = await Run("verify-manifest", new() { ["folder"] = "data", ["manifest"] = "manifest.csv" });
        Assert.Equal(1, check.ExitCode);
        Assert.Contains("changed  a.txt", check.Output);
        Assert.Contains("new      new.txt", check.Output);
    }

    [Fact]
    public async Task Zip_respects_pattern_and_keeps_folders()
    {
        Files();
        var r = await Run("zip", new() { ["folder"] = "data", ["pattern"] = "*.csv", ["out"] = "out/data.zip" });
        Assert.Equal(0, r.ExitCode);
        using var zip = ZipFile.OpenRead(Path.Combine(_dir, "out", "data.zip"));
        Assert.Equal(new[] { "sub/b.csv" }, zip.Entries.Select(e => e.FullName));
    }

    [Fact]
    public async Task Cleanup_is_a_dry_run_unless_applied()
    {
        Files();
        var old = Path.Combine(_dir, "data", "a.txt");
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-40));
        var dry = await Run("cleanup", new() { ["folder"] = "data", ["olderThanDays"] = "30" });
        Assert.Contains("would delete a.txt", dry.Output);
        Assert.True(File.Exists(old));
        await Run("cleanup", new() { ["folder"] = "data", ["olderThanDays"] = "30", ["apply"] = "true" });
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(Path.Combine(_dir, "data", "sub", "b.csv")));
    }

    [Fact]
    public async Task Bad_arguments_fail_the_step_instead_of_crashing()
    {
        Assert.Equal(2, (await Run("zip", new() { ["folder"] = "data" })).ExitCode);
        Assert.Equal(2, (await Run("nonsense", new())).ExitCode);
    }

    [Fact]
    public void History_round_trips_and_aggregates()
    {
        var history = new RunHistory(Path.Combine(_dir, "runs", "h.jsonl"));
        StepResult S(string id, StepStatus st, double sec) =>
            new() { StepId = id, Status = st, Attempts = 1, Duration = TimeSpan.FromSeconds(sec), StartedAt = new DateTime(2025, 7, 1) };
        history.Append(new JobResult("j", "r1", DateTime.Now, TimeSpan.FromSeconds(3), new[] { S("a", StepStatus.Succeeded, 1), S("b", StepStatus.Failed, 2) }));
        history.Append(new JobResult("j", "r2", DateTime.Now, TimeSpan.FromSeconds(3), new[] { S("a", StepStatus.Succeeded, 3), S("b", StepStatus.Succeeded, 2) }));
        File.AppendAllText(history.Path, "{\"Job\":\"torn");

        Assert.Equal(2, history.Read().Count);
        var stats = history.Stats().ToDictionary(s => s.StepId);
        Assert.Equal(1.0, stats["a"].SuccessRate);
        Assert.Equal(2.0, stats["a"].AverageDuration.TotalSeconds);
        Assert.Equal(0.5, stats["b"].SuccessRate);
        Assert.Equal(new DateTime(2025, 7, 1), stats["b"].LastFailure);
    }
}
