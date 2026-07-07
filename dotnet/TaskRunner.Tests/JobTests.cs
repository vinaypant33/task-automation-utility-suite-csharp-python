using TaskRunner.Core.Jobs;

namespace TaskRunner.Tests;

public class JobTests
{
    internal static StepDefinition Step(string id, params string[] deps) =>
        new() { Id = id, Run = $"echo {id}", DependsOn = deps.ToList() };

    internal static JobDefinition Job(params StepDefinition[] steps) => new() { Name = "t", Steps = steps.ToList() };

    [Fact]
    public void Layers_group_independent_steps()
    {
        var job = Job(Step("a"), Step("b"), Step("c", "a"), Step("d", "a", "b"), Step("e", "d"));
        var layers = Planner.Layers(job).Select(l => string.Join(",", l.Select(s => s.Id))).ToList();
        Assert.Equal(new[] { "a,b", "c,d", "e" }, layers);
    }

    [Fact]
    public void Cycle_is_reported_with_the_steps_that_cannot_run()
    {
        var job = Job(Step("a"), Step("b", "c"), Step("c", "b"), Step("d", "c"));
        var ex = Assert.Throws<JobFileException>(() => Planner.Layers(job));
        Assert.Contains("b, c, d", ex.Message);
    }

    [Fact]
    public void Downstream_follows_indirect_dependents()
    {
        var job = Job(Step("a"), Step("b", "a"), Step("c", "b"), Step("x"));
        Assert.Equal(new[] { "b", "c" }, Planner.Downstream(job, "a").Order());
    }

    [Fact]
    public void Validation_lists_every_problem()
    {
        var job = Job(Step("a"), Step("a"), new StepDefinition { Id = "both", Run = "x", Task = "zip" }, Step("c", "missing"));
        var ex = Assert.Throws<JobFileException>(() => JobLoader.Validate(job));
        Assert.Contains("'a' is used twice", ex.Message);
        Assert.Contains("exactly one of 'run' or 'task'", ex.Message);
        Assert.Contains("unknown step 'missing'", ex.Message);
    }

    [Fact]
    public void Variables_expand_in_order_with_dates_and_overrides()
    {
        var path = Path.Combine(Path.GetTempPath(), $"job-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
            // comments and trailing commas are allowed
            {
              "name": "v",
              "variables": { "root": "data", "day": "${now:yyyyMMdd}", "out": "${root}/out-${day}", },
              "steps": [ { "id": "s", "run": "tool --to ${out}", "with": { "f": "${root}" } } ],
            }
            """);
        try
        {
            var job = JobLoader.Load(path, new Dictionary<string, string> { ["root"] = "elsewhere" }, new DateTime(2025, 7, 4));
            Assert.Equal("tool --to elsewhere/out-20250704", job.Steps[0].Run);
            Assert.Equal("elsewhere", job.Steps[0].With["f"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Unknown_variable_is_an_error()
    {
        Assert.Throws<JobFileException>(() =>
            JobLoader.ExpandText("${nope}", new Dictionary<string, string>(), DateTime.Now));
    }

    [Fact]
    public void Example_job_in_the_repository_is_valid()
    {
        var job = JobLoader.Load(Path.Combine(RepoRoot(), "jobs", "daily-orders.json"));
        Assert.Equal(5, Planner.Layers(job).Count);
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "jobs"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repository root not found");
    }
}
