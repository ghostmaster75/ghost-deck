namespace GhostDeck.Contracts;

public sealed record SensorDefinition(
    string Key, string Label, string Unit, double Min, double Max,
    string Category, string SourceHint = "auto", bool Optional = false);

/// <summary>Optional: a plugin that contributes sensors to the editor catalog.</summary>
public interface ISensorSource
{
    IReadOnlyList<SensorDefinition> Catalog { get; }
    event Action? CatalogChanged;
}

public sealed record SensorReading(
    string Id, string Hardware, string HardwareType, string Type, string Name, double Value);

/// <summary>One JSON line sent by the GhostDeck.Sensors service at every cycle.</summary>
public sealed record SensorFrame(
    List<SensorDefinition> Catalog,
    Dictionary<string, double> Values,
    List<SensorReading> Raw);

public static class SensorPipe
{
    public const string Name = "ghost-deck-sensors";
}
