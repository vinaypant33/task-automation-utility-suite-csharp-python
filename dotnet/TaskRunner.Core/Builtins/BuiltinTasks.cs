using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TaskRunner.Core.Execution;
using TaskRunner.Core.Jobs;

namespace TaskRunner.Core.Builtins;

/// <summary>Tasks done in-process by the runner rather than by a script.</summary>
public interface IBuiltinTask
{
    string Name { get; }
    StepOutcome Run(TaskArgs args, CancellationToken cancel);
}

/// <summary>A built-in task's "with" arguments, with paths resolved against the step's folder.</summary>
public sealed class TaskArgs(IReadOnlyDictionary<string, string> values, string workingDirectory)
{
    public string WorkingDirectory { get; } = workingDirectory;

    public string Required(string key) =>
        values.TryGetValue(key, out var v) && v.Length > 0 ? v : throw new ArgumentException($"missing argument '{key}'");

    public string Optional(string key, string fallback) => values.TryGetValue(key, out var v) ? v : fallback;

    public string Path(string key) => System.IO.Path.GetFullPath(Required(key), WorkingDirectory);

    public int Int(string key, int fallback) =>
        values.TryGetValue(key, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;

    public bool Bool(string key, bool fallback) => values.TryGetValue(key, out var v) ? bool.Parse(v) : fallback;
}

public sealed class BuiltinTaskRunner : IStepRunner
{
    private readonly Dictionary<string, IBuiltinTask> _tasks;

    public BuiltinTaskRunner(IEnumerable<IBuiltinTask>? tasks = null)
    {
        _tasks = (tasks ?? Defaults()).ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
    }

    public static IEnumerable<IBuiltinTask> Defaults() =>
        new IBuiltinTask[] { new HashManifestTask(), new VerifyManifestTask(), new ZipTask(), new CleanupTask() };

    public IReadOnlyCollection<string> Names => _tasks.Keys;

    public Task<StepOutcome> RunAsync(StepDefinition step, string workingDirectory, CancellationToken cancel)
    {
        if (!_tasks.TryGetValue(step.Task ?? "", out var task))
            return Task.FromResult(new StepOutcome(2, $"unknown built-in task '{step.Task}'; known: {string.Join(", ", Names)}"));
        // file work is synchronous; run it off the scheduler so the timeout can fire
        return Task.Run(() =>
        {
            try
            {
                return task.Run(new TaskArgs(step.With, workingDirectory), cancel);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or FormatException or UnauthorizedAccessException)
            {
                return new StepOutcome(2, $"{step.Task}: {ex.Message}");
            }
        }, cancel);
    }

    internal static string Summary(object o) => JsonSerializer.Serialize(o);

    internal static IEnumerable<string> Files(string folder, string pattern) =>
        Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal);

    internal static string Relative(string root, string file) => System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');

    internal static string Sha256(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }
}

/// <summary>Writes path,size,sha256 for every file under a folder: a record of exactly what was produced.</summary>
public sealed class HashManifestTask : IBuiltinTask
{
    public string Name => "hash-manifest";

    public StepOutcome Run(TaskArgs a, CancellationToken cancel)
    {
        var folder = a.Path("folder");
        var outFile = a.Path("out");
        var sb = new StringBuilder("path,size,sha256\n");
        long bytes = 0;
        var count = 0;
        foreach (var f in BuiltinTaskRunner.Files(folder, a.Optional("pattern", "*")))
        {
            cancel.ThrowIfCancellationRequested();
            if (System.IO.Path.GetFullPath(f) == outFile) continue;
            var size = new FileInfo(f).Length;
            sb.Append(CultureInfo.InvariantCulture, $"{BuiltinTaskRunner.Relative(folder, f)},{size},{BuiltinTaskRunner.Sha256(f)}\n");
            bytes += size;
            count++;
        }
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outFile)!);
        File.WriteAllText(outFile, sb.ToString());
        return new StepOutcome(0, BuiltinTaskRunner.Summary(new { task = Name, files = count, bytes, manifest = outFile }));
    }
}

/// <summary>Compares a folder to a manifest; fails if anything is missing, changed or new.</summary>
public sealed class VerifyManifestTask : IBuiltinTask
{
    public string Name => "verify-manifest";

    public StepOutcome Run(TaskArgs a, CancellationToken cancel)
    {
        var folder = a.Path("folder");
        var manifest = a.Path("manifest");
        var expected = File.ReadLines(manifest).Skip(1).Where(l => l.Length > 0)
            .Select(l => l.Split(',')).ToDictionary(p => p[0], p => p[2]);
        var actual = BuiltinTaskRunner.Files(folder, "*")
            .Where(f => System.IO.Path.GetFullPath(f) != manifest)
            .ToDictionary(f => BuiltinTaskRunner.Relative(folder, f), f => f);

        var missing = expected.Keys.Where(k => !actual.ContainsKey(k)).ToList();
        var added = actual.Keys.Where(k => !expected.ContainsKey(k)).ToList();
        var changed = expected.Where(kv => actual.ContainsKey(kv.Key) && BuiltinTaskRunner.Sha256(actual[kv.Key]) != kv.Value)
            .Select(kv => kv.Key).ToList();

        var lines = missing.Select(m => $"missing  {m}").Concat(changed.Select(c => $"changed  {c}")).Concat(added.Select(n => $"new      {n}"));
        var ok = missing.Count + changed.Count + added.Count == 0;
        var summary = BuiltinTaskRunner.Summary(new { task = Name, files = expected.Count, missing = missing.Count, changed = changed.Count, added = added.Count });
        return new StepOutcome(ok ? 0 : 1, string.Join('\n', lines.Append(summary)));
    }
}

/// <summary>Zips a folder (optionally a pattern) and checks the archive opens with the right entry count.</summary>
public sealed class ZipTask : IBuiltinTask
{
    public string Name => "zip";

    public StepOutcome Run(TaskArgs a, CancellationToken cancel)
    {
        var folder = a.Path("folder");
        var outFile = a.Path("out");
        var files = BuiltinTaskRunner.Files(folder, a.Optional("pattern", "*"))
            .Where(f => System.IO.Path.GetFullPath(f) != outFile).ToList();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outFile)!);
        if (File.Exists(outFile)) File.Delete(outFile);
        using (var zip = ZipFile.Open(outFile, ZipArchiveMode.Create))
        {
            foreach (var f in files)
            {
                cancel.ThrowIfCancellationRequested();
                zip.CreateEntryFromFile(f, BuiltinTaskRunner.Relative(folder, f), CompressionLevel.Optimal);
            }
        }
        using var check = ZipFile.OpenRead(outFile);
        if (check.Entries.Count != files.Count)
            return new StepOutcome(1, $"zip check failed: {check.Entries.Count} entries, expected {files.Count}");
        return new StepOutcome(0, BuiltinTaskRunner.Summary(new { task = Name, files = files.Count, bytes = new FileInfo(outFile).Length, zip = outFile }));
    }
}

/// <summary>Deletes files matching a pattern that are older than N days. Dry run unless apply=true.</summary>
public sealed class CleanupTask : IBuiltinTask
{
    public string Name => "cleanup";

    public StepOutcome Run(TaskArgs a, CancellationToken cancel)
    {
        var folder = a.Path("folder");
        var days = a.Int("olderThanDays", 30);
        var apply = a.Bool("apply", false);
        var cutoff = DateTime.Now.AddDays(-days);
        var old = Directory.Exists(folder)
            ? BuiltinTaskRunner.Files(folder, a.Optional("pattern", "*")).Where(f => File.GetLastWriteTime(f) < cutoff).ToList()
            : new List<string>();
        if (apply) foreach (var f in old) File.Delete(f);
        var lines = old.Select(f => $"{(apply ? "deleted" : "would delete")} {BuiltinTaskRunner.Relative(folder, f)}");
        return new StepOutcome(0, string.Join('\n', lines.Append(BuiltinTaskRunner.Summary(new { task = Name, files = old.Count, applied = apply }))));
    }
}
