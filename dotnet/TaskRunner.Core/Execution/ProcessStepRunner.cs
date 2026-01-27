using System.Diagnostics;
using System.Text;
using TaskRunner.Core.Jobs;

namespace TaskRunner.Core.Execution;

/// <summary>
/// Runs a step's command line as a child process (no shell, so no shell globbing:
/// autokit expands its own patterns). On cancellation the whole process tree is killed.
/// </summary>
public sealed class ProcessStepRunner : IStepRunner
{
    public async Task<StepOutcome> RunAsync(StepDefinition step, string workingDirectory, CancellationToken cancel)
    {
        var parts = SplitCommandLine(step.Run ?? throw new ArgumentException($"step '{step.Id}' has no command"));
        if (parts.Count == 0) throw new ArgumentException($"step '{step.Id}' has an empty command");

        var psi = new ProcessStartInfo(parts[0])
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in parts.Skip(1)) psi.ArgumentList.Add(arg);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        var output = new StringBuilder();
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };

        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new StepOutcome(127, $"could not start '{parts[0]}': {ex.Message}");
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancel);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        process.WaitForExit(); // flush the async output readers
        lock (output) return new StepOutcome(process.ExitCode, output.ToString());
    }

    /// <summary>Splits on spaces, honouring double quotes ("a b" is one argument).</summary>
    public static List<string> SplitCommandLine(string commandLine)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false, hasToken = false;
        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasToken) args.Add(current.ToString());
                current.Clear();
                hasToken = false;
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }
        if (inQuotes) throw new ArgumentException($"unbalanced quotes in: {commandLine}");
        if (hasToken) args.Add(current.ToString());
        return args;
    }
}
