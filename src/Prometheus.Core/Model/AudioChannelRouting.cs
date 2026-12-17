using System.Text.Json.Serialization;

namespace Prometheus.Core.Model;

/// <summary>Zero-based source channels for the left and right outputs. Null outputs are silent.</summary>
public sealed record AudioChannelRouting(
    [property: JsonPropertyName("left")] int? Left,
    [property: JsonPropertyName("right")] int? Right)
{
    [JsonPropertyName("mute_left")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MuteLeft { get; init; }

    [JsonPropertyName("mute_right")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MuteRight { get; init; }

    public static AudioChannelRouting Original(int sourceChannels) => new(0, sourceChannels > 1 ? 1 : 0);
}
