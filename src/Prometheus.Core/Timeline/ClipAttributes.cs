using System.Text.Json;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;

namespace Prometheus.Core.Timeline;

public static class ClipAttributes
{
    public static void Apply(Clip target, Clip? source)
    {
        target.Enabled = source?.Enabled ?? true;
        target.Speed = source?.Speed ?? Rational.One;
        target.GainDb = source?.GainDb ?? 0;
        target.Balance = source?.Balance ?? 0;
        target.Visual = source == null ? new ClipVisualState() : Clone(source.Visual);
        target.Effects = source == null ? [] : Clone(source.Effects);
        target.KeyframeTracks = source == null ? [] : Clone(source.KeyframeTracks);
        target.SamMaskTarget = source?.SamMaskTarget ?? SamMaskTarget.Opacity;
        target.ShapeMask = source?.ShapeMask is { } shape ? Clone(shape) : null;
        target.SamMaskFeatherPixels = source?.SamMaskFeatherPixels ?? 0;
        target.SamMaskExpandPixels = source?.SamMaskExpandPixels ?? 0;
        target.SamMaskInverted = source?.SamMaskInverted ?? false;
        target.MaskLayersInitialized = source?.MaskLayersInitialized ?? true;
        target.MaskLayers = source == null ? [] : Clone(source.MaskLayers);
        var effectIds = new Dictionary<string, string>();
        foreach (var effect in target.Effects)
        {
            var previous = effect.Id;
            effect.Id = Guid.NewGuid().ToString("N");
            effectIds.Add(previous, effect.Id);
        }
        KeyframeAnimation.RemapEffectInstances(target, effectIds);
        foreach (var mask in target.MaskLayers)
        {
            mask.Id = Guid.NewGuid().ToString("N");
            if (mask.Target.StartsWith(SamMaskTarget.EffectPrefix, StringComparison.Ordinal) &&
                effectIds.TryGetValue(mask.Target[SamMaskTarget.EffectPrefix.Length..], out var changed))
                mask.Target = SamMaskTarget.EffectPrefix + changed;
        }
    }

    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
}
