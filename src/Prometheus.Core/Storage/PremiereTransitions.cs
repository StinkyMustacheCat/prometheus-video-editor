using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Timeline;

namespace Prometheus.Core.Storage;

public static class PremiereTransitions
{
    internal const string DissolveName = "Cross Dissolve";
    internal const string DissolveMatch = "AE.ADBE Cross Dissolve New";

    internal sealed record Cut(Clip Left, Clip Right, long Start, long Pivot, long End)
    {
        public long Lead => Pivot - Start;
        public long Tail => End - Pivot;
    }

    public static bool CanKeep(Project project, Sequence sequence, VideoTransition transition) =>
        EditableCut(project, sequence, transition) != null;

    internal static Cut? EditableCut(Project project, Sequence sequence, VideoTransition transition)
    {
        // Both editors need real source handles for the editable dissolve.
        if (transition.Kind != VideoTransitionOperations.Dissolve || transition.Mgt != null || transition.RepeatEdgeFrames ||
            VideoTransitionOperations.Window(sequence, transition) is not { } window ||
            !window.Left.Enabled || !window.Right.Enabled ||
            !CanUseHandles(window.Left) || !CanUseHandles(window.Right) ||
            window.Left.Speed != Rational.One || window.Right.Speed != Rational.One ||
            VideoTransitionOperations.MaximumFrames(project, sequence, window.Left.Id, window.Right.Id, transition.Kind) <
                transition.DurationFrames)
            return null;

        var pivot = PremiereXmlExport.Frames(window.Right.TimelineStart, sequence.Fps);
        var leftEnd = PremiereXmlExport.Frames(window.Left.TimelineStart + window.Left.Duration, sequence.Fps);
        if (pivot != leftEnd || pivot < window.BeforeFrames ||
            new Rational(pivot, 1) / sequence.Fps != window.Right.TimelineStart)
            return null;
        return new(window.Left, window.Right, pivot - window.BeforeFrames, pivot,
            pivot + transition.DurationFrames - window.BeforeFrames);

        bool CanUseHandles(Clip clip) => clip.NestedContent != null ||
            project.Assets.Any(asset => asset.Id == clip.AssetId && asset.Source.Kind is not ("mgt" or "generated"));
    }
}
