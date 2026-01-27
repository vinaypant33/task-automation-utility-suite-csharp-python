using TaskRunner.Core.Jobs;

namespace TaskRunner.Core.Execution;

/// <summary>Runs one attempt of a step. Cancellation means the step timed out or the run was stopped.</summary>
public interface IStepRunner
{
    Task<StepOutcome> RunAsync(StepDefinition step, string workingDirectory, CancellationToken cancel);
}
