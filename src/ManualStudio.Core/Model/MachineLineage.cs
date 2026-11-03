namespace ManualStudio.Core.Model;

/// <summary>A machine followed by its base machines, most specific first.</summary>
public sealed class MachineLineage
{
    public MachineLineage(IReadOnlyList<Machine> chain)
    {
        if (chain.Count == 0)
            throw new ArgumentException("Lineage needs at least one machine.", nameof(chain));
        Chain = chain;
    }

    public IReadOnlyList<Machine> Chain { get; }
    public Machine Machine => Chain[0];
    public IReadOnlyList<string> Features => Machine.Features;
    public int? SeriesId => Chain.Select(m => m.SeriesId).FirstOrDefault(id => id is not null);
    public IEnumerable<int> MachineIds => Chain.Select(m => m.Id);

    /// <summary>Position of a machine in the chain (0 = most specific), or -1.</summary>
    public int Depth(int machineId)
    {
        for (var i = 0; i < Chain.Count; i++)
            if (Chain[i].Id == machineId)
                return i;
        return -1;
    }

    /// <summary>Variable value from the machine or its nearest base machine that sets it.</summary>
    public string? Variable(string key)
    {
        foreach (var machine in Chain)
            if (machine.Variables.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value;
        return null;
    }

    public IReadOnlyDictionary<string, string> MergedVariables()
    {
        var merged = new Dictionary<string, string>();
        foreach (var machine in Chain.Reverse())
            foreach (var (key, value) in machine.Variables)
                if (!string.IsNullOrWhiteSpace(value))
                    merged[key] = value;
        return merged;
    }

    /// <summary>Builds the lineage by following <see cref="Machine.BaseMachineId"/>; stops on cycles.</summary>
    public static MachineLineage Build(Machine machine, Func<int, Machine?> load)
    {
        var chain = new List<Machine> { machine };
        var seen = new HashSet<int> { machine.Id };
        var current = machine;
        while (current.BaseMachineId is int baseId && seen.Add(baseId))
        {
            var next = current.BaseMachine ?? load(baseId);
            if (next is null)
                break;
            chain.Add(next);
            current = next;
        }
        return new MachineLineage(chain);
    }
}
