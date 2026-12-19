using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Prometheus.Client.Services;

namespace Prometheus.Client.Views;

internal sealed class ExportRangeBar : Control
{
    private const double Inset = 8;
    private static readonly IBrush Rail = new SolidColorBrush(Color.Parse("#30353E"));
    private static readonly IBrush Selection = new SolidColorBrush(Color.Parse("#A5621E"));
    private static readonly IBrush Handle = new SolidColorBrush(Color.Parse("#FFB454"));
    private static readonly Pen CursorPen = new(Brushes.WhiteSmoke, 2);
    private enum Part { None, Cursor, In, Out }
    private Part _drag;
    private double _duration;
    private double _position;
    private ExportTimeRange _range = new(0, 0);
    private bool _editable;

    internal event Action<double>? SeekRequested;
    internal event Action<bool, double>? EdgeRequested;
    internal double FrameDuration { get; set; } = 1d / 60;

    internal ExportRangeBar()
    {
        Height = 34;
        Focusable = true;
        ToolTip.SetTip(this, "Arrastra el lector o los tiradores de entrada y salida.");
    }

    internal void Update(double duration, ExportTimeRange range, double position, bool editable)
    {
        _duration = duration;
        _position = position;
        _range = range;
        _editable = editable;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var width = Math.Max(0, Bounds.Width - Inset * 2);
        if (width <= 0) return;
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        context.DrawRectangle(Rail, null, new(Inset, 13, width, 9), 3, 3);
        var left = At(_range.StartSeconds);
        var right = Math.Max(left, At(_range.EndSeconds));
        context.DrawRectangle(Selection, null, new(left, 13, right - left, 9), 2, 2);
        if (_duration <= 0) return;
        context.DrawRectangle(Handle, null, new(left - 4, 8, 8, 20), 3, 3);
        context.DrawRectangle(Handle, null, new(right - 4, 8, 8, 20), 3, 3);
        var current = At(_position);
        context.DrawLine(CursorPen, new(current, 4), new(current, 31));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_duration <= 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var x = e.GetPosition(this).X;
        var left = Math.Abs(At(_range.StartSeconds) - x);
        var right = Math.Abs(At(_range.EndSeconds) - x);
        _drag = _editable && Math.Min(left, right) <= 8 ? left <= right ? Part.In : Part.Out : Part.Cursor;
        Focus();
        e.Pointer.Capture(this);
        Apply(x);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag != Part.None) Apply(e.GetPosition(this).X);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag == Part.None) return;
        Apply(e.GetPosition(this).X);
        _drag = Part.None;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _drag = Part.None;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is not (Key.Left or Key.Right)) return;
        var delta = e.Key == Key.Right ? FrameDuration : -FrameDuration;
        if (_editable && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            EdgeRequested?.Invoke(true, _range.StartSeconds + delta);
        else if (_editable && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            EdgeRequested?.Invoke(false, _range.EndSeconds + delta);
        else SeekRequested?.Invoke(_position + delta);
        e.Handled = true;
    }

    private double At(double time) => Inset + (Bounds.Width - Inset * 2) *
        (_duration == 0 ? 0 : Math.Clamp(time / _duration, 0, 1));

    private void Apply(double x)
    {
        var seconds = Math.Clamp((x - Inset) / Math.Max(1, Bounds.Width - Inset * 2), 0, 1) * _duration;
        if (_drag == Part.Cursor) SeekRequested?.Invoke(seconds);
        else EdgeRequested?.Invoke(_drag == Part.In, seconds);
    }
}
