using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Prometheus.Client.Services;
using SkiaSharp;

namespace Prometheus.Client.Views;

internal sealed class ExportPreviewPane : StackPanel, IDisposable
{
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _placeholder = new() { TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14) };
    private readonly TextBlock _times = new() { Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap };
    private readonly Button _play = new() { Name = "ExportPreviewPlay", Content = "Reproducir", MinWidth = 90 };
    private readonly Button _in = new() { Name = "ExportPreviewIn", Content = "Entrada aquí" };
    private readonly Button _out = new() { Name = "ExportPreviewOut", Content = "Salida aquí" };
    private readonly ExportRangeBar _bar = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(83) };
    private readonly PlaybackTransport _transport;
    private Session _session;
    private ExportTimeRange _range;
    private bool _locked, _audioOnly, _disposed;
    private double _lastFrame = double.NaN;

    private sealed class Session(ExportPreviewSource source)
    {
        internal ExportPreviewSource Source { get; } = source;
        private readonly CancellationTokenSource _closing = new();
        private ExportPreview? _renderer;
        internal Task<SKBitmap>? Frame { get; private set; }

        internal Task<SKBitmap> Render(double time) => Frame = Task.Run(async () =>
        {
            _closing.Token.ThrowIfCancellationRequested();
            _renderer ??= new ExportPreview(Source);
            return await _renderer.RenderAsync(time, _closing.Token);
        }, _closing.Token);

        internal async Task CloseAsync()
        {
            _closing.Cancel();
            try { if (Frame != null) await Frame; }
            catch (Exception) { }
            finally { _renderer?.Dispose(); _closing.Dispose(); }
        }
    }

    internal event Action<bool, double>? EdgeRequested;

    internal ExportPreviewPane(ExportPreviewSource source)
    {
        _session = new(source);
        _transport = new(() => _session.Source.Project);
        _range = new(0, _transport.EndSeconds);
        Spacing = 8;
        var surface = new Grid();
        surface.Children.Add(_image);
        surface.Children.Add(_placeholder);
        Children.Add(new Border { Height = 244, Background = new SolidColorBrush(Color.Parse("#090B0E")),
            BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.Parse("#30353E")),
            CornerRadius = new CornerRadius(5), ClipToBounds = true, Child = surface });
        AutomationProperties.SetName(_bar, "Lector e intervalo de exportación");
        Children.Add(_bar);
        var buttons = new WrapPanel();
        foreach (var item in new[] { _play, _in, _out })
        {
            item.Margin = new Thickness(0, 0, 7, 4);
            AutomationProperties.SetAutomationId(item, item.Name);
            buttons.Children.Add(item);
        }
        Children.Add(buttons);
        Children.Add(_times);
        _play.Click += (_, _) =>
        {
            if (_transport.IsPlaying) { _transport.Pause(); return; }
            if (_transport.PositionSeconds < _range.StartSeconds || _transport.PositionSeconds >= _range.EndSeconds)
                _transport.Seek(_range.StartSeconds);
            _transport.TogglePlayback();
        };
        _in.Click += (_, _) => EdgeRequested?.Invoke(true, _transport.PositionSeconds);
        _out.Click += (_, _) => EdgeRequested?.Invoke(false, _transport.PositionSeconds);
        _bar.EdgeRequested += (start, seconds) => EdgeRequested?.Invoke(start, seconds);
        _bar.SeekRequested += seconds =>
        {
            _transport.Pause();
            _transport.Seek(Math.Clamp(seconds, 0, _transport.EndSeconds));
        };
        _transport.PositionChanged += seconds =>
        {
            if (_transport.IsPlaying && seconds >= _range.EndSeconds)
            {
                _transport.Pause();
                _transport.Seek(_range.EndSeconds);
            }
            UpdateControls();
        };
        _transport.PlayingChanged += playing => _play.Content = playing ? "Pausar" : "Reproducir";
        _timer.Tick += async (_, _) => await RenderAsync();
        AttachedToVisualTree += (_, _) => { _timer.Start(); UpdateControls(); };
    }

    internal void SetSource(ExportPreviewSource source, ExportTimeRange range, bool locked, bool audioOnly)
    {
        var changed = !ReferenceEquals(_session.Source, source);
        var rangeChanged = range != _range;
        if (changed)
        {
            _transport.Pause();
            _ = _session.CloseAsync();
            _session = new(source);
            Repaint();
        }
        var modeChanged = _audioOnly != audioOnly;
        _range = range;
        _locked = locked;
        _audioOnly = audioOnly;
        if (modeChanged) Repaint();
        if (changed || rangeChanged && (_transport.PositionSeconds < range.StartSeconds || _transport.PositionSeconds > range.EndSeconds))
        {
            _transport.Pause();
            _transport.Seek(range.StartSeconds);
        }
        UpdateControls();
    }

    private void UpdateControls()
    {
        _bar.FrameDuration = 1 / _transport.FrameRate;
        _bar.Update(_transport.EndSeconds, _range, _transport.PositionSeconds, !_locked);
        _play.IsEnabled = _range.DurationSeconds > 0;
        _in.IsEnabled = _out.IsEnabled = !_locked && _transport.EndSeconds > 0;
        _times.Text = $"Lector {ExportMediaPlan.Timecode(_transport.PositionSeconds)}    " +
            $"Entrada {ExportMediaPlan.Timecode(_range.StartSeconds)}    Salida {ExportMediaPlan.Timecode(_range.EndSeconds)}";
        if (_audioOnly) _placeholder.Text = "Salida de solo audio";
        else if (_range.DurationSeconds <= 0) _placeholder.Text = "No hay un intervalo disponible";
    }

    private async Task RenderAsync()
    {
        if (_disposed || _audioOnly || _range.DurationSeconds <= 0 || _session.Frame is { IsCompleted: false }) return;
        var fps = _transport.FrameRate;
        var whole = new ExportTimeRange(0, _transport.EndSeconds);
        var range = _transport.PositionSeconds >= _range.StartSeconds && _transport.PositionSeconds <= _range.EndSeconds
            ? _range : whole;
        var time = range.FrameAt(Math.Clamp(_transport.PositionSeconds, range.StartSeconds, range.EndSeconds), fps);
        if (time == _lastFrame) return;
        _lastFrame = time;
        var session = _session;
        try
        {
            using var frame = await session.Render(time);
            if (_disposed || _audioOnly || session != _session) return;
            using var skImage = SKImage.FromBitmap(frame);
            using var data = skImage.Encode(SKEncodedImageFormat.Png, 90)
                ?? throw new IOException("No se pudo mostrar el fotograma.");
            using var bytes = new MemoryStream(data.ToArray());
            var previous = _image.Source as Bitmap;
            _image.Source = new Bitmap(bytes);
            previous?.Dispose();
            _placeholder.Text = "";
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!_disposed && session == _session) _placeholder.Text = "Fotograma no disponible";
        }
    }

    private void Repaint()
    {
        (_image.Source as Bitmap)?.Dispose();
        _image.Source = null;
        _lastFrame = double.NaN;
        _placeholder.Text = "";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _transport.Pause();
        Repaint();
        _ = _session.CloseAsync();
    }
}
