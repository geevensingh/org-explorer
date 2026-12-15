using System.IO;
using System.Text.Json;

namespace OrgExplorer.Desktop.Smoke;

internal sealed class DesktopScenarioSelection
{
    private readonly Dictionary<string, string[]> scaleWorkers;
    internal string[] Smoke { get; }
    internal string[] HighResolution { get; }
    internal string[] Scale { get; }
    internal IEnumerable<string> All => Smoke.Concat(Scale);

    internal DesktopScenarioSelection(string directory)
    {
        Smoke = Read("DesktopScenarios.json");
        Scale = Read("UiScaleScenarios.json");
        if (All.Distinct().Count() != All.Count())
            throw new InvalidOperationException("PR desktop smoke and explicit UI scale manifests must not overlap.");
        HighResolution = Smoke.Where(name => name == "smoke-responsive-layout").ToArray();
        scaleWorkers = ReadWorkers("UiScaleWorkers.json", Scale, ["prefix", "tail"]);

        Dictionary<string, string[]> ReadWorkers(string file, string[] expected, string[] keys)
        {
            var groups = JsonSerializer.Deserialize<Dictionary<string, string[]>>(
                File.ReadAllText(Path.Combine(directory, file)));
            if (groups is null || groups.Count != keys.Length || keys.Any(key => !groups.ContainsKey(key)) ||
                groups.Values.Any(names => names is null || names.Length == 0 || names.Any(string.IsNullOrWhiteSpace)) ||
                !groups.Values.SelectMany(names => names).Order().SequenceEqual(expected.Order()))
                throw new InvalidOperationException($"{file} must contain every required scenario exactly once in its two workers.");
            return groups;
        }

        string[] Read(string file)
        {
            var names = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(directory, file)));
            if (names is null || names.Length == 0 || names.Any(string.IsNullOrWhiteSpace) ||
                names.Distinct().Count() != names.Length)
                throw new InvalidOperationException("Desktop manifests must contain nonempty unique scenario names.");
            return names;
        }
    }

    internal string[] Select(string? requested) => requested switch
    {
        null => Smoke,
        "--ui-scale" => throw new ArgumentException("UI scale requires isolated --ui-scale-prefix and --ui-scale-tail workers."),
        "--ui-scale-prefix" => scaleWorkers["prefix"],
        "--ui-scale-tail" => scaleWorkers["tail"],
        _ when All.Contains(requested) => [requested],
        _ => throw new ArgumentException("Unknown desktop scenario. Available: " +
            string.Join(", ", All) + ", --ui-scale-prefix, --ui-scale-tail")
    };
}
