using System;

namespace Prometheus.Client.Services;

internal sealed class PrerenderIdleDelay
{
    private TimeSpan _lastActivity;
    private TimeSpan? _lastEdit;
    private int _editCount;

    internal void RecordActivity(TimeSpan now, TimeSpan baseline, bool edited)
    {
        if (_lastEdit is { } previous && now - previous >= baseline)
        {
            _lastEdit = null;
            _editCount = 0;
        }
        if (edited)
        {
            _lastEdit = now;
            _editCount = Math.Min(5, _editCount + 1);
        }
        _lastActivity = now;
    }

    internal TimeSpan Remaining(TimeSpan now, TimeSpan baseline)
    {
        var delay = baseline * (1 + 0.5 * Math.Max(0, _editCount - 1));
        return TimeSpan.FromTicks(Math.Max(0, (delay - (now - _lastActivity)).Ticks));
    }
}
