using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Prometheus.Client.Panels;

namespace Prometheus.Client.Views;

public partial class MainWindow
{
    private MonitorPanelView? _presentedMonitor;
    private WindowState _stateBeforePresentation;
    private bool _syncPresentationControls;
    private readonly DispatcherTimer _hidePresentationControls = new() { Interval = TimeSpan.FromSeconds(2.5) };

    private void InitializePresentation()
    {
        var transport = _projectController.Transport;
        PresentationPlay.Click += (_, _) => TogglePresentationPlayback();
        PresentationExit.Click += (_, _) => StopPresentation();
        PresentationPosition.ValueChanged += (_, e) =>
        {
            if (_presentedMonitor != null && !_syncPresentationControls)
            {
                transport.Pause();
                transport.Seek(e.NewValue);
            }
        };
        PresentationSurface.AddHandler(PointerMovedEvent, (_, _) => RevealPresentationControls(),
            RoutingStrategies.Tunnel, handledEventsToo: true);
        PresentationSurface.AddHandler(PointerPressedEvent, (_, _) => RevealPresentationControls(),
            RoutingStrategies.Tunnel, handledEventsToo: true);
        _hidePresentationControls.Tick += (_, _) =>
        {
            _hidePresentationControls.Stop();
            if (_presentedMonitor != null && transport.IsPlaying && !PresentationControls.IsPointerOver)
            {
                PresentationControls.IsVisible = false;
                PresentationSurface.Cursor = new Cursor(StandardCursorType.None);
                PresentationSurface.Focus();
            }
        };
        PresentationControls.PointerExited += (_, _) => RevealPresentationControls();
        transport.PositionChanged += _ => RefreshPresentationControls();
        transport.PlayingChanged += _ =>
        {
            if (_presentedMonitor == null) return;
            RefreshPresentationControls();
            RevealPresentationControls();
        };
        _projectController.StateChanged += RefreshPresentationControls;
    }

    internal void StartPresentation(MonitorPanelView monitor)
    {
        if (_presentedMonitor != null || _projectController.Transport.EndSeconds <= 0) return;
        _stateBeforePresentation = WindowState;
        _presentedMonitor = monitor;
        PresentationSurface.IsVisible = true;
        monitor.MoveViewportToPresentation(PresentationViewport);
        EditorSurface.IsVisible = false;
        WindowState = WindowState.FullScreen;
        PresentationSurface.Focus();
        RefreshPresentationControls();
        RevealPresentationControls();
    }

    private void StopPresentation()
    {
        if (_presentedMonitor is not { } monitor) return;
        _presentedMonitor = null;
        _hidePresentationControls.Stop();
        PresentationSurface.Cursor = null;
        EditorSurface.IsVisible = true;
        monitor.RestoreViewport(PresentationViewport);
        PresentationSurface.IsVisible = false;
        WindowState = _stateBeforePresentation;
        _spacePressed = false;
    }

    private void TogglePresentationPlayback()
    {
        var transport = _projectController.Transport;
        if (!transport.IsPlaying && transport.PositionSeconds >= transport.EndSeconds) transport.GoToStart();
        transport.TogglePlayback();
    }

    private void RefreshPresentationControls()
    {
        if (_presentedMonitor == null) return;
        var transport = _projectController.Transport;
        _syncPresentationControls = true;
        PresentationPosition.Maximum = Math.Max(0, transport.EndSeconds);
        PresentationPosition.Value = Math.Min(transport.PositionSeconds, PresentationPosition.Maximum);
        PresentationPlay.Content = transport.IsPlaying ? "Pausar" : "Reproducir";
        var elapsed = TimeSpan.FromSeconds(transport.PositionSeconds);
        var duration = TimeSpan.FromSeconds(transport.EndSeconds);
        PresentationTime.Text = $"{FormatPresentationTime(elapsed)} / {FormatPresentationTime(duration)}";
        _syncPresentationControls = false;
    }

    private static string FormatPresentationTime(TimeSpan time) =>
        $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";

    private void RevealPresentationControls()
    {
        if (_presentedMonitor == null) return;
        PresentationSurface.Cursor = null;
        PresentationControls.IsVisible = true;
        _hidePresentationControls.Stop();
        if (_projectController.Transport.IsPlaying) _hidePresentationControls.Start();
    }

    private void HandlePresentationKey(KeyEventArgs e)
    {
        RevealPresentationControls();
        if (e.KeyModifiers != KeyModifiers.None) return;
        switch (e.Key)
        {
            case Key.Escape:
                StopPresentation();
                break;
            case Key.Space when e.Source is not Button:
                if (!_spacePressed) TogglePresentationPlayback();
                _spacePressed = true;
                break;
            case Key.Left when e.Source is not Slider:
                _projectController.Transport.StepFrames(-1);
                break;
            case Key.Right when e.Source is not Slider:
                var transport = _projectController.Transport;
                if (transport.PositionSeconds < transport.EndSeconds) transport.StepFrames(1);
                break;
            default:
                return;
        }
        e.Handled = true;
    }
}
