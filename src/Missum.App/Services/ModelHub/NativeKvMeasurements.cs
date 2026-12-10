using System.Text.Json;

namespace Missum.App.Services.ModelHub;

/// <summary>
/// KV cache bytes per token the running native llama build really stored, per architecture: kv-measurements.json
/// in the native state directory, written by the supervisor from its session snapshots (workers/coding/
/// kv_measurements.py). Only the build the supervisor runs now (currentRuntime) counts: another build may store a
/// cache differently.
/// </summary>
public sealed class NativeKvMeasurements
{
    private readonly Dictionary<string, double> _bytesPerToken;

    private NativeKvMeasurements(Dictionary<string, double> bytesPerToken) => _bytesPerToken = bytesPerToken;

    public static NativeKvMeasurements Empty { get; } = new(new(StringComparer.OrdinalIgnoreCase));

    /// <summary>Measured bytes per token of an architecture, or null without a measurement of the current build.</summary>
    public double? BytesPerToken(string? architecture) =>
        architecture is not null && _bytesPerToken.TryGetValue(architecture, out var value) ? value : null;

    public static NativeKvMeasurements Load(string stateDirectory)
    {
        try
        {
            var path = Path.Combine(stateDirectory, "kv-measurements.json");
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Empty;
        }
    }

    internal static NativeKvMeasurements Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("currentRuntime", out var current) || current.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("runtimes", out var runtimes) || !runtimes.TryGetProperty(current.GetString()!, out var runtime)
                || !runtime.TryGetProperty("architectures", out var architectures) || architectures.ValueKind != JsonValueKind.Object)
                return Empty;
            var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var architecture in architectures.EnumerateObject())
                if (architecture.Value.TryGetProperty("bytesPerToken", out var value) && value.TryGetDouble(out var number) && number > 0)
                    values[architecture.Name] = number;
            return new(values);
        }
        catch (JsonException)
        {
            return Empty;
        }
    }
}
