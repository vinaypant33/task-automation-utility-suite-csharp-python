namespace TaskRunner.Core.Jobs;

/// <summary>Orders steps by their dependencies.</summary>
public static class Planner
{
    /// <summary>
    /// Kahn's algorithm, grouped into layers: every step in a layer depends only on
    /// steps in earlier layers, so a layer's steps may run in parallel.
    /// Throws <see cref="JobFileException"/> naming the steps in a cycle.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<StepDefinition>> Layers(JobDefinition job)
    {
        var byId = job.Steps.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var remaining = job.Steps.ToDictionary(s => s.Id, s => s.DependsOn.Count, StringComparer.OrdinalIgnoreCase);
        var dependents = job.Steps.ToDictionary(s => s.Id, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var s in job.Steps)
            foreach (var d in s.DependsOn) dependents[d].Add(s.Id);

        var layers = new List<IReadOnlyList<StepDefinition>>();
        // keep file order within a layer so plans are stable
        var ready = job.Steps.Where(s => remaining[s.Id] == 0).ToList();
        var done = 0;
        while (ready.Count > 0)
        {
            layers.Add(ready);
            done += ready.Count;
            var next = new List<StepDefinition>();
            foreach (var s in ready)
                foreach (var child in dependents[s.Id])
                    if (--remaining[child] == 0) next.Add(byId[child]);
            ready = job.Steps.Where(next.Contains).ToList();
        }

        if (done != job.Steps.Count)
        {
            var stuck = remaining.Where(kv => kv.Value > 0).Select(kv => kv.Key).OrderBy(k => k);
            throw new JobFileException($"dependency cycle: these steps can never run: {string.Join(", ", stuck)}");
        }
        return layers;
    }

    /// <summary>Every step that depends on <paramref name="id"/>, directly or not.</summary>
    public static ISet<string> Downstream(JobDefinition job, string id)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(new[] { id });
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var s in job.Steps.Where(s => s.DependsOn.Contains(current, StringComparer.OrdinalIgnoreCase)))
                if (result.Add(s.Id)) queue.Enqueue(s.Id);
        }
        return result;
    }
}
