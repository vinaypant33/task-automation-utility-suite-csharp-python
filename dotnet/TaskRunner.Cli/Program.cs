using System.Globalization;
using TaskRunner.Core.Builtins;
using TaskRunner.Core.Execution;
using TaskRunner.Core.Jobs;

const string Usage = """
    taskrunner <command> [options]

      run <job.json> [--dry-run] [--var name=value]... [--history runs/history.jsonl]
      plan <job.json> [--var name=value]...     show the steps in run order
      validate <job.json>                       check a job file without running it
      history [--history runs/history.jsonl]    success rate and duration per step
      tasks                                     list built-in tasks

    Paths in a job are relative to the current folder. Exit code 0 = every step
    succeeded, 1 = a step failed or was skipped, 2 = the job file is invalid.
    """;

var inv = CultureInfo.InvariantCulture;
var (command, positional, vars, flags) = Parse(args);
var historyPath = flags.GetValueOrDefault("history", Path.Combine("runs", "history.jsonl"));

try
{
    switch (command)
    {
        case "run":
        {
            var job = JobLoader.Load(JobPath(positional), vars);
            var dryRun = flags.ContainsKey("dry-run");
            var executor = new JobExecutor(new ProcessStepRunner(), new BuiltinTaskRunner());
            executor.StepStarted += s => Console.WriteLine($"  start  {s.Id}");
            executor.StepFinished += r =>
            {
                var extra = r.Attempts > 1 ? $" after {r.Attempts} attempts" : "";
                Console.WriteLine($"  {Label(r.Status),-6} {r.StepId} ({r.Duration.TotalSeconds.ToString("0.00", inv)} s){extra}" +
                                  (r.Error is null ? "" : $"  - {r.Error}"));
                if (r.Status is StepStatus.Failed or StepStatus.TimedOut && r.OutputTail.Length > 0)
                    Console.WriteLine(Indent(r.OutputTail));
                else if (r.Summary is { } s)
                    Console.WriteLine($"         {s.GetRawText()}");
            };
            Console.WriteLine($"{(dryRun ? "Dry run of" : "Running")} '{job.Name}' ({job.Steps.Count} steps, up to {job.MaxParallel} at once)");
            var result = await executor.RunAsync(job, dryRun);
            if (!dryRun) new RunHistory(historyPath).Append(result);
            Console.WriteLine($"{(result.Succeeded ? "OK" : "FAILED")}: {result.Steps.Count(s => s.Ok)} ok, {result.Failed} failed, " +
                              $"{result.Skipped} skipped in {result.Duration.TotalSeconds.ToString("0.00", inv)} s");
            return result.Succeeded ? 0 : 1;
        }
        case "plan":
        {
            var job = JobLoader.Load(JobPath(positional), vars);
            var n = 1;
            foreach (var layer in Planner.Layers(job))
            {
                Console.WriteLine($"Stage {n++}{(layer.Count > 1 ? " (parallel)" : "")}");
                foreach (var s in layer)
                    Console.WriteLine($"  {s.Id,-18} {(s.IsBuiltin ? $"[{s.Task}] " + string.Join(" ", s.With.Select(kv => $"{kv.Key}={kv.Value}")) : s.Run)}");
            }
            return 0;
        }
        case "validate":
        {
            var job = JobLoader.Load(JobPath(positional), vars);
            Console.WriteLine($"{job.Name}: {job.Steps.Count} steps, {Planner.Layers(job).Count} stages, valid");
            return 0;
        }
        case "history":
        {
            var stats = new RunHistory(historyPath).Stats();
            if (stats.Count == 0) Console.WriteLine($"No runs recorded in {historyPath}");
            foreach (var s in stats)
                Console.WriteLine($"{s.Job,-20} {s.StepId,-18} runs {s.Runs,3}  ok {s.SuccessRate.ToString("P0", inv),5}  " +
                                  $"avg {s.AverageDuration.TotalSeconds.ToString("0.00", inv),6} s" +
                                  (s.LastFailure is { } f ? $"  last failure {f:yyyy-MM-dd HH:mm}" : ""));
            return 0;
        }
        case "tasks":
            foreach (var name in new BuiltinTaskRunner().Names.Order()) Console.WriteLine(name);
            return 0;
        default:
            Console.WriteLine(Usage);
            return command == "help" ? 0 : 2;
    }
}
catch (JobFileException ex)
{
    Console.Error.WriteLine($"invalid job file:{Environment.NewLine}{Indent(ex.Message)}");
    return 2;
}
catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or ArgumentException)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 2;
}

static string JobPath(List<string> positional) =>
    positional.FirstOrDefault() ?? throw new ArgumentException("give the job file, e.g. jobs/daily-orders.json");

static string Label(StepStatus s) => s switch
{
    StepStatus.Succeeded => "ok",
    StepStatus.Failed => "FAIL",
    StepStatus.TimedOut => "TIME",
    StepStatus.Skipped => "skip",
    _ => "plan",
};

static string Indent(string text) => string.Join(Environment.NewLine, text.Split('\n').Select(l => "         " + l.TrimEnd()));

static (string, List<string>, Dictionary<string, string>, Dictionary<string, string>) Parse(string[] a)
{
    var command = a.Length > 0 ? a[0] : "help";
    var positional = new List<string>();
    var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 1; i < a.Length; i++)
    {
        if (a[i] == "--var" && i + 1 < a.Length)
        {
            var kv = a[++i].Split('=', 2);
            if (kv.Length != 2) throw new ArgumentException($"--var expects name=value, got '{a[i]}'");
            vars[kv[0]] = kv[1];
        }
        else if (a[i].StartsWith("--"))
        {
            var key = a[i][2..];
            flags[key] = key is "dry-run" || i + 1 >= a.Length || a[i + 1].StartsWith("--") ? "true" : a[++i];
        }
        else positional.Add(a[i]);
    }
    return (command, positional, vars, flags);
}
