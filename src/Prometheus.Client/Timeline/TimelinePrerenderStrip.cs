using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Prometheus.Client.Services;

namespace Prometheus.Client.Timeline;

public sealed class TimelinePrerenderStrip : Control
{
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#E95152"));
    private static readonly IBrush Yellow = new SolidColorBrush(Color.Parse("#FFCA52"));
    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#62C783"));
    private static readonly IPen Dotted = new Pen(Yellow, 3, new DashStyle([1, 1.5], 0));
    private static readonly IBrush Surface = new SolidColorBrush(Color.Parse("#141414"));
    private IReadOnlyList<PrerenderBar> _bars = [];

    internal TimelineCanvasControl? Timeline { get; set; }
    internal void Update(IReadOnlyList<PrerenderBar> bars)
    {
        _bars = bars;
        InvalidateVisual();
    }

    public TimelinePrerenderStrip()
    {
        Height = 8;
        ClipToBounds = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Surface, new Rect(Bounds.Size));
        if (Timeline == null) return;
        foreach (var bar in _bars)
        {
            var left = Math.Clamp(Timeline.TimeToPixels(bar.Span.Start), 0, Bounds.Width);
            var right = Math.Clamp(Timeline.TimeToPixels(bar.Span.End), 0, Bounds.Width);
            if (right <= left) continue;
            var brush = bar.Span.Heavy ? bar.Ready ? Green : Red : Yellow;
            if (!bar.Ready && !bar.Span.Heavy)
                context.DrawLine(Dotted, new Point(left, 4), new Point(right, 4));
            else
                context.FillRectangle(brush, new Rect(left, 2, right - left, 4));
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Timeline == null) return;
        var time = Timeline.PixelsToTime(e.GetPosition(this).X);
        var bar = _bars.FirstOrDefault(item => time >= item.Span.Start && time < item.Span.End);
        var text = bar == null ? "Prerender · menú con clic derecho" :
            (bar.Span.Heavy ? "Tramo pesado" : "Tramo sencillo") +
            (bar.Ready ? " · listo para el perfil H.264" : " · pendiente de prerender");
        if (!Equals(ToolTip.GetTip(this), text)) ToolTip.SetTip(this, text);
    }
}
