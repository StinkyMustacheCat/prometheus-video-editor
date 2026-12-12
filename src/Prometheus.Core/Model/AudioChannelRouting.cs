using System.Text.Json.Serialization;

namespace Prometheus.Core.Model;

/// <summary>Zero-based source channels for the left and right outputs. Null outputs are silent.</summary>
public sealed record AudioChannelRouting(
    [property: JsonPropertyName("left")] int? Left,
    [property: JsonPropertyName("right")] int? Right);
