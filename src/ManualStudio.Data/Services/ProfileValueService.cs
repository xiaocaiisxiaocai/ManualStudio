using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Import;
using Kind = ManualStudio.Import.VariableDetector.Kind;

namespace ManualStudio.Data.Services;

/// <summary>One value as written in a manual, how often and in which sections.</summary>
public sealed record ProfileValue(string Key, string Text, int Count, IReadOnlyList<string> Sections);

public sealed record ProfileUnifyResult(int Modules, int Replacements, int Notices);

/// <summary>
/// An imported manual that names several supply voltages, air pressures or model references keeps them as literal text.
/// This lists them and, once a person has decided, turns the chosen spellings into the machine variable everywhere (shared
/// sections included), so later changes are made in one place. Supply and air pressure are stored in the machine data; the
/// model variable is the machine's own code.
/// </summary>
public sealed class ProfileValueService(ManualService manuals, LibraryService library, MachineService machines)
{
    /// <summary>Values of one kind in the manual's own text, most frequent first (the machine's own model is left out).</summary>
    public IReadOnlyList<ProfileValue> Scan(Manual manual, Kind kind)
    {
        var own = kind == Kind.Model && machines.Get(manual.MachineId) is { } machine ? VariableDetector.KeyOf(kind, machine.Code) : null;
        var found = new Dictionary<string, (string Text, int Count, List<string> Sections)>();
        var seen = new HashSet<int>();
        foreach (var node in manual.Nodes.Where(n => n.ModuleId is int))
        {
            if (!seen.Add(node.ModuleId!.Value) || manuals.LoadNodeContent(node) is not { } content
                || content.Module.Type == ModuleType.Bom)
                continue;
            foreach (var text in content.Blocks.SelectMany(b => b.Texts()))
                foreach (var value in VariableDetector.FindValues(kind, text))
                {
                    var key = VariableDetector.KeyOf(kind, value);
                    if (key == own)
                        continue;
                    var entry = found.TryGetValue(key, out var existing) ? existing : (value, 0, []);
                    if (!entry.Sections.Contains(content.Title))
                        entry.Sections.Add(content.Title);
                    found[key] = (entry.Text, entry.Count + 1, entry.Sections);
                }
        }
        return found.Select(f => new ProfileValue(f.Key, f.Value.Text, f.Value.Count, f.Value.Sections))
            .OrderByDescending(v => v.Count).ToList();
    }

    /// <summary>
    /// Replaces the chosen spellings with the kind's variable and removes the import's 【待確認】 notice of that kind.
    /// <paramref name="value"/> is stored as the machine's value for supply and air pressure.
    /// </summary>
    public ProfileUnifyResult Apply(Manual manual, Kind kind, IReadOnlySet<string> replaceKeys, string? value, string? author)
    {
        value = value?.Trim();
        var stores = kind != Kind.Model;
        if (stores && string.IsNullOrEmpty(value))
            throw new InvalidOperationException("請先填寫正確的值。");
        var machine = machines.Get(manual.MachineId) ?? throw new InvalidOperationException("找不到機型。");
        var shared = manuals.SharedModuleIds(manual);
        int modules = 0, replacements = 0, notices = 0;
        foreach (var node in manual.Nodes.Where(n => n.ModuleId is not null).ToList())
        {
            var content = manuals.LoadNodeContent(node);
            if (content is null)
                continue;
            var removed = content.Blocks.RemoveAll(b => VariableDetector.IsConflictNotice(kind, b));
            var count = 0;
            if (content.Module.Type != ModuleType.Bom)
                foreach (var block in content.Blocks)
                    block.MapTexts(text => VariableDetector.ReplaceValues(kind, text, key =>
                    {
                        var pick = replaceKeys.Contains(key);
                        if (pick) count++;
                        return pick;
                    }));
            if (count == 0 && removed == 0)
                continue;
            if (shared.Contains(content.Module.Id) && library.Get(content.Module.Id) is { } module)
            {
                module.Blocks = content.Blocks;
                library.Save(module, author, "統一" + VariableDetector.VariableOf(kind));
            }
            else
            {
                manuals.SaveNodeContent(manual, node, content.Title, content.Blocks, content.Condition, author);
            }
            modules++;
            replacements += count;
            notices += removed;
        }
        if (stores)
        {
            machine.Variables[VariableDetector.VariableOf(kind)] = value!;
            machines.Save(machine);
        }
        return new ProfileUnifyResult(modules, replacements, notices);
    }
}
