using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Views;

internal sealed record ExportSetupResult(string Path, GpuExportOptions Options, bool AddToQueue = false,
    ExportFollowUp? FollowUp = null, string? ResumeProjectId = null, string? ResumeProjectPath = null,
    string? ResumeSequenceId = null, ExportTimeRange? EffectiveRange = null);

internal sealed class ExportSetupDialog : Window
{
    private static readonly (ExportFormat Format, string Label)[] Formats =
    [
        (ExportFormat.Mp4, "MP4 · H.264 + AAC"),
        (ExportFormat.Hevc, "MP4 · HEVC/H.265 + AAC"),
        (ExportFormat.ProRes422, "MOV · ProRes 422 + PCM"),
        (ExportFormat.ProRes4444, "MOV · ProRes 4444 con alfa + PCM"),
        (ExportFormat.Wav, "WAV · solo audio")
    ];

    private ExportFormat SelectedFormat => Formats[Math.Clamp(_format.SelectedIndex, 0, Formats.Length - 1)].Format;
    private readonly Project _project;
    private readonly Sequence _sequence;
    private readonly string? _projectPath;
    private readonly ExportPreviewSource _currentPreview;
    private readonly ExportPreviewPane _preview;
    private ExportTimeRange? _customRange;
    private readonly CheckBox _reveal = new() { Name = "ExportRevealOnFinish", Content = "Abrir carpeta y seleccionar el archivo" };
    private readonly CheckBox _play = new() { Name = "ExportPlayOnFinish", Content = "Reproducir al finalizar" };
    private readonly CheckBox _reviewCleanup = new() { Name = "ExportReviewCleanup", Content = "Revisar limpieza al terminar" };
    private readonly ComboBox _format;
    private readonly ComboBox _encoder;
    private readonly ComboBox _resolution;
    private readonly TextBlock _resolutionLabel;
    private readonly TextBlock _encoderLabel;
    private readonly TextBlock _qualityLabel;
    private readonly TextBlock _extension;
    private readonly CheckBox _offline;
    private readonly CheckBox _recoverable;
    private RecoverableExport.Checkpoint? _checkpoint;
    private RecoverableExport.Space? _space;
    private readonly TextBox _folder;
    private readonly TextBox _name;
    private readonly ComboBox _range;
    private readonly ComboBox _quality;
    private readonly NumericUpDown _videoRate;
    private readonly ComboBox _audioRate;
    private readonly TextBlock _summary;
    private readonly TextBlock _readiness;
    private readonly Button _start;
    private readonly Button _queue;
    private bool _advanced;
    private bool _overwriteArmed;
    private ExportSetupResult? _validatedRequest;
    private CancellationTokenSource? _validationCancellation;
    private int _validationVersion;
    private bool _closed;
    private sealed record Validation(ExportSetupResult? Request, string Issue, ExportInspection? Inspection,
        RecoverableExport.Checkpoint? Checkpoint = null, RecoverableExport.Space? Space = null, double? PreparedVideo = null,
        ExportPreviewSource? SavedPreview = null);
    private readonly StackPanel _advancedPanel;
    private readonly Button _advancedButton;

    public ExportSetupDialog(Project project, string? projectPath, string? outputPath = null, ExportFormat? suggestedFormat = null)
    {
        _project = ProjectStore.Clone(project);
        _sequence = _project.ActiveSequence ?? throw new InvalidOperationException("No hay montaje activo.");
        _projectPath = projectPath;
        var previewProject = ProjectStore.Clone(_project);
        ProjectRecoveryStore.ResolveRelativeMedia(previewProject, projectPath);
        _currentPreview = new(previewProject, projectPath);
        _preview = new ExportPreviewPane(_currentPreview);
        _preview.EdgeRequested += ChangeRangeEdge;
        Title = "Exportar montaje";
        Width = 890;
        Height = 585;
        MinWidth = 680;
        MinHeight = 465;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#121212"));

        var root = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 8, 0) };
        var header = new TextBlock { Text = $"{_sequence.Name}  ·  {_sequence.Width} × {_sequence.Height}  ·  {_sequence.Fps.Seconds:0.##} FPS",
            FontSize = 14, Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 10) };
        root.Children.Add(Caption("Formato"));
        _format = new ComboBox { Name = "ExportFormat", ItemsSource = Formats.Select(item => item.Label).ToArray(),
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        root.Children.Add(_format);
        _resolutionLabel = Caption("Resolución de salida · conserva la proporción");
        root.Children.Add(_resolutionLabel);
        _resolution = new ComboBox { Name = "ExportResolution", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { $"Del montaje · {_sequence.Width} × {_sequence.Height}" }.Concat(CanvasResolutions.Levels.Select(level =>
            {
                try { var size = CanvasResolutions.AtShortEdge(_sequence.Width, _sequence.Height, level);
                    return $"{level} · {size.Width} × {size.Height}"; }
                catch (ArgumentException) { return $"{level} · supera el límite de dimensiones"; }
            })).ToArray(), SelectedIndex = 0 };
        _resolution.SelectionChanged += (_, _) =>
        {
            if (_videoRate != null && _quality is { SelectedIndex: >= 0 and < 3 })
                _videoRate.Value = PresetRate(_quality.SelectedIndex);
            Refresh();
        };
        ToolTip.SetTip(_resolution, "Compone directamente a esta resolución desde los originales. No cambia el lienzo del proyecto.");
        root.Children.Add(_resolution);
        _encoderLabel = Caption("Codificador de vídeo");

        _encoder = new ComboBox { ItemsSource = new[] { "Automático · según Procesamiento", "GPU del equipo", "CPU" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };

        _format.SelectionChanged += (_, _) =>
        {
            if (_videoRate != null && _quality is { SelectedIndex: >= 0 and < 3 })
                _videoRate.Value = PresetRate(_quality.SelectedIndex);
            Refresh();
        };
        _encoder.SelectionChanged += (_, _) => Refresh();

        root.Children.Add(Caption("Carpeta de salida"));
        var folderRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _folder = new TextBox { Name = "ExportFolder", Text = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) };
        if (string.IsNullOrWhiteSpace(_folder.Text))
            _folder.Text = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        _folder.TextChanged += (_, _) => Refresh();
        Grid.SetColumn(_folder, 0);
        folderRow.Children.Add(_folder);
        var browse = new Button { Content = "Examinar…", Classes = { "nle-btn" } };
        browse.Click += async (_, _) =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                { Title = "Elegir carpeta de exportación", AllowMultiple = false });
            if (folders.Count > 0) _folder.Text = folders[0].Path.LocalPath;
        };
        Grid.SetColumn(browse, 1);
        folderRow.Children.Add(browse);
        root.Children.Add(folderRow);

        root.Children.Add(Caption("Nombre del archivo"));
        var nameRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _name = new TextBox { Name = "ExportName", Text = ExportPresentation.SuggestedName(project, _sequence) };
        _name.TextChanged += (_, _) => Refresh();
        nameRow.Children.Add(_name);
        _extension = new TextBlock { Text = ".mp4", VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_extension, 1);
        nameRow.Children.Add(_extension);
        root.Children.Add(nameRow);

        root.Children.Add(Caption("Rango"));
        _range = new ComboBox { Name = "ExportRange", ItemsSource = new[] { "Montaje completo", "Marcas del montaje", "Intervalo personalizado" }, SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        _range.SelectionChanged += (_, _) => Refresh();
        root.Children.Add(_range);

        _offline = new CheckBox { Name = "ExportAllowOffline", Content = "Permitir medios sin conexión" };
        ToolTip.SetTip(_offline, "Usa vistas ligeras locales y conserva el tiempo cuando faltan medios.");
        _offline.IsCheckedChanged += (_, _) => Refresh();
        root.Children.Add(_offline);
        _recoverable = new CheckBox { Name = "ExportRecoverable", Content = "Guardar tramos para reanudar" };
        ToolTip.SetTip(_recoverable, "Conserva los tramos terminados al pausar. Para reanudar, elige la misma carpeta y nombre.");
        _recoverable.IsCheckedChanged += (_, _) => Refresh();
        root.Children.Add(_recoverable);

        _qualityLabel = Caption("Calidad de vídeo");

        _quality = new ComboBox { ItemsSource = new[] { "Archivo ligero", "Equilibrada", "Alta", "Personalizada" },
            SelectedIndex = 1, HorizontalAlignment = HorizontalAlignment.Stretch };
        _quality.SelectionChanged += (_, _) =>
        {
            if (_videoRate != null && _quality.SelectedIndex is >= 0 and < 3)
                _videoRate.Value = PresetRate(_quality.SelectedIndex);
            Refresh();
        };


        _advancedButton = new Button { Content = "▸ Avanzado", Classes = { "nle-btn" }, HorizontalAlignment = HorizontalAlignment.Left };
        root.Children.Add(_advancedButton);
        _advancedPanel = new StackPanel { Spacing = 7, IsVisible = false };
        _advancedPanel.Children.Add(_encoderLabel);
        _advancedPanel.Children.Add(_encoder);
        _advancedPanel.Children.Add(_qualityLabel);
        _advancedPanel.Children.Add(_quality);
        _advancedPanel.Children.Add(Caption("Vídeo · bitrate objetivo (Mbps)"));
        _videoRate = new NumericUpDown { Minimum = 1, Maximum = 100, Increment = 1,
            Value = PresetRate(1), Width = 130, HorizontalAlignment = HorizontalAlignment.Left };
        _videoRate.ValueChanged += (_, _) =>
        {
            if (_quality != null && _quality.SelectedIndex is >= 0 and < 3 &&
                _videoRate.Value != PresetRate(_quality.SelectedIndex)) _quality.SelectedIndex = 3;
            Refresh();
        };
        _advancedPanel.Children.Add(_videoRate);
        _advancedPanel.Children.Add(Caption("Audio AAC"));
        _audioRate = new ComboBox { ItemsSource = new[] { "128 kbps", "192 kbps", "256 kbps", "320 kbps" }, SelectedIndex = 1,
            Width = 150, HorizontalAlignment = HorizontalAlignment.Left };
        _audioRate.SelectionChanged += (_, _) => Refresh();
        _advancedPanel.Children.Add(_audioRate);
        root.Children.Add(_advancedPanel);
        _advancedButton.Click += (_, _) =>
        {
            _advanced = !_advanced;
            _advancedButton.Content = _advanced ? "▾ Avanzado" : "▸ Avanzado";
            Refresh();
        };

        _summary = new TextBlock { TextWrapping = TextWrapping.Wrap };

        _readiness = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancelar", Classes = { "nle-btn" } };
        cancel.Click += (_, _) => Close(null);
        _start = new Button { Name = "ExportStart", Content = "Exportar", Classes = { "nle-accent" }, MinWidth = 115 };
        _queue = new Button { Content = "Añadir a la cola", Classes = { "nle-btn" } };
        _start.Click += (_, _) => Submit(addToQueue: false);
        _queue.Click += (_, _) => Submit(addToQueue: true);
        actions.Children.Add(cancel);
        actions.Children.Add(_queue);
        actions.Children.Add(_start);
        var reader = new StackPanel { Spacing = 9, Margin = new Thickness(0, 0, 7, 0), Children = { _preview, _summary } };
        var body = new Grid { ColumnDefinitions = new("1.15*,8,1*") };
        var settings = new ScrollViewer { Content = root, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetColumn(settings, 2);
        body.Children.Add(new ScrollViewer { Content = reader });
        body.Children.Add(settings);
        var after = new WrapPanel();
        foreach (var item in new[] { _reveal, _play, _reviewCleanup })
        {
            item.Margin = new Thickness(0, 0, 13, 0);
            after.Children.Add(item);
        }
        ToolTip.SetTip(_reviewCleanup, "Abre la revisión de descargas después de verificar la salida.");
        var actionLine = new Grid { ColumnDefinitions = new("*,Auto"), MinHeight = 34 };
        actionLine.Children.Add(new ScrollViewer { Content = _readiness, MaxHeight = 60,
            Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(actions, 1);
        actions.VerticalAlignment = VerticalAlignment.Center;
        actionLine.Children.Add(actions);
        var footer = new StackPanel { Spacing = 5, Children = { new Separator(), after, actionLine } };
        var layout = new Grid { Margin = new Thickness(16, 12), RowDefinitions = new("Auto,*,Auto") };
        Grid.SetRow(body, 1);
        Grid.SetRow(footer, 2);
        layout.Children.Add(header);
        layout.Children.Add(body);
        layout.Children.Add(footer);
        Content = layout;
        foreach (var control in new Control[] { _format, _folder, _name, _range, _offline, _recoverable,
                     _reveal, _play, _reviewCleanup, _start })
            Avalonia.Automation.AutomationProperties.SetAutomationId(control, control.Name);
        Opened += (_, _) =>
        {
            if (Screens.ScreenFromWindow(this) is not { } screen) return;
            Width = Math.Min(Width, Math.Max(MinWidth, screen.WorkingArea.Width / screen.Scaling - 24));
            Height = Math.Min(Height, Math.Max(MinHeight, screen.WorkingArea.Height / screen.Scaling - 42));
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _validationVersion++;
            _validationCancellation?.Cancel();
            _preview.Dispose();
        };
        if (outputPath != null)
        {
            _folder.Text = Path.GetDirectoryName(outputPath);
            _name.Text = Path.GetFileNameWithoutExtension(outputPath);
            var preferred = suggestedFormat ?? (Path.GetExtension(outputPath).ToLowerInvariant() switch
            {
                ".wav" => ExportFormat.Wav,
                ".mov" => ExportFormat.ProRes422,
                _ => ExportFormat.Mp4
            });
            _format.SelectedIndex = Math.Max(0, Array.FindIndex(Formats, item => item.Format == preferred));
        }
        Refresh();
    }

    private void Submit(bool addToQueue)
    {
        if (_validatedRequest is not { } result || !_start.IsEnabled) return;
        if (File.Exists(result.Path) && (!_overwriteArmed || _overwriteQueue != addToQueue))
        {
            _overwriteArmed = true;
            _overwriteQueue = addToQueue;
            _queue.Content = addToQueue ? "Confirmar reemplazo" : "Añadir a la cola";
            _start.Content = addToQueue ? "Reemplazar y exportar" : "Confirmar reemplazo";
            _readiness.Text = "El archivo ya existe. Confirma para reemplazarlo.";
            return;
        }
        Close(result with { AddToQueue = addToQueue, Options = result.Options with { Overwrite = _overwriteArmed },
            FollowUp = new(_reveal.IsChecked == true, _play.IsChecked == true,
                _reviewCleanup.IsChecked == true, ShowReview: true) });
    }

    private bool _overwriteQueue;

    private ExportTimeRange SelectedRange() =>
        ExportTimeRange.Resolve(_sequence, _range.SelectedIndex == 1, _range.SelectedIndex == 2 ? _customRange : null);

    private void ChangeRangeEdge(bool start, double seconds)
    {
        if (_checkpoint != null || _sequence.DurationSeconds <= 0) return;
        var range = SelectedRange();
        var duration = _sequence.DurationSeconds;
        var fps = Math.Max(1, _sequence.Fps.Seconds);
        var min = Math.Min(duration, 1 / fps);
        if (range.DurationSeconds < min) range = new(0, duration);
        var snapped = Math.Round(seconds * fps) / fps;
        _customRange = start ? new(Math.Clamp(snapped, 0, Math.Max(0, range.EndSeconds - min)), range.EndSeconds) :
            new(range.StartSeconds, Math.Clamp(snapped, Math.Min(duration, range.StartSeconds + min), duration));
        _preview.SetSource(_currentPreview, _customRange, locked: false, SelectedFormat == ExportFormat.Wav);
        if (_range.SelectedIndex != 2) _range.SelectedIndex = 2;
        else Refresh();
    }

    private static TextBlock Caption(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };

    private int PresetRate(int index)
    {
        var size = OutputSize();
        var baseline = ExportPresentation.BalancedBitrate(size.Width, size.Height, _sequence.Fps.Seconds, SelectedFormat);
        return index switch { 0 => Math.Max(4, baseline / 2), 2 => Math.Min(100, baseline * 2), _ => baseline };
    }

    private (int Width, int Height) OutputSize()
    {
        var index = _resolution?.SelectedIndex ?? 0;
        if (index <= 0) return (_sequence.Width, _sequence.Height);
        try { return CanvasResolutions.AtShortEdge(_sequence.Width, _sequence.Height, CanvasResolutions.Levels[index - 1]); }
        catch (ArgumentException) { return (0, 0); } // TryBuild reports the unsupported dimensions.
    }


    private bool TryReadRequest(out ExportSetupResult? result, out string issue)
    {
        result = null;
        issue = "";
        var folder = (_folder.Text ?? "").Trim();
        var name = (_name.Text ?? "").Trim();
        var format = SelectedFormat;
        var extension = SequenceExportService.Extension(format);
        if (!Directory.Exists(folder)) issue = "Selecciona una carpeta existente.";
        else if (name.Length == 0 || name is "." or ".." || name != Path.GetFileName(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".mov", StringComparison.OrdinalIgnoreCase))
            issue = $"Escribe un nombre válido, sin la extensión {extension}.";
        if (issue.Length > 0) return false;
        var path = Path.GetFullPath(Path.Combine(folder, name + extension));
        var size = OutputSize();
        var options = new GpuExportOptions(_range.SelectedIndex == 1, (int)(_videoRate.Value ?? 0),
            new[] { 128, 192, 256, 320 }[Math.Clamp(_audioRate.SelectedIndex, 0, 3)], format,
            SequenceExportService.IsProRes(format) ? ExportEncoder.Cpu : (ExportEncoder)Math.Clamp(_encoder.SelectedIndex, 0, 2),
            _offline.IsChecked == true, Recoverable: SequenceExportService.SupportsRecovery(format) && _recoverable.IsChecked == true,
            Width: format == ExportFormat.Wav ? null : size.Width, Height: format == ExportFormat.Wav ? null : size.Height,
            Range: _range.SelectedIndex == 2 ? _customRange ?? new(0, _sequence.DurationSeconds) : null);
        result = new ExportSetupResult(path, options);
        return true;
    }

    private Task<Validation> ValidateRequestAsync(ExportSetupResult request, CancellationToken cancellation) => Task.Run(() =>
    {
        cancellation.ThrowIfCancellationRequested();
        var checkpoint = SequenceExportService.SupportsRecovery(request.Options.Format) ? RecoverableExport.Find(request.Path) : null;
        if (checkpoint != null)
        {
            var preview = RecoverableExport.ReadPreview(checkpoint);
            return new Validation(request with { Options = checkpoint.Options with { Recoverable = true, Resume = true },
                ResumeProjectId = checkpoint.ProjectId, ResumeProjectPath = preview.ProjectPath,
                ResumeSequenceId = checkpoint.SequenceId, EffectiveRange = new(checkpoint.StartSeconds, checkpoint.EndSeconds) },
                "", null, checkpoint, checkpoint.Space, SavedPreview: preview);
        }
        var (inspection, media) = SequenceExportService.Prepare(_project, _projectPath, request.Path, request.Options, cancellation);
        RecoverableExport.Space? space = null;
        var issue = string.Join(Environment.NewLine, inspection.Issues);
        if (request.Options.Recoverable && inspection.Ready)
        {
            space = RecoverableExport.Estimate(request.Path, inspection.EndSeconds - inspection.StartSeconds,
                request.Options.VideoBitrateMbps, request.Options.AudioBitrateKbps);
            if (!space.Fits) issue = "Espacio insuficiente para el MP4 y sus tramos.";
        }
        cancellation.ThrowIfCancellationRequested();
        double? prepared = null;
        if (inspection.Ready && !request.Options.Recoverable && PrerenderPlan.Supports(request.Options.Format) &&
            PrerenderSettings.Load().Enabled && Directory.Exists(PrerenderCache.Root))
        {
            var output = ExportPresentation.OutputSequence(_sequence, request.Options);
            var spans = PrerenderPlan.Build(_project, _projectPath, media!, output, request.Options,
                inspection.StartSeconds, inspection.EndSeconds);
            if (spans.Count > 0)
                prepared = spans.Where(span => PrerenderCache.Find(span, request.Options.Format) != null).Sum(span => span.Frames) /
                    (double)spans.Sum(span => span.Frames);
        }
        var ready = issue.Length == 0 ? request with { EffectiveRange = new(inspection.StartSeconds, inspection.EndSeconds) } : null;
        return new Validation(ready, issue, inspection, Space: space, PreparedVideo: prepared);
    }, cancellation);

    private async void Refresh()
    {
        if (_closed || _start == null || _summary == null || _readiness == null || _videoRate == null || _audioRate == null) return;
        var version = ++_validationVersion;
        var priorCheckpoint = _checkpoint;
        _validationCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _validationCancellation = cancellation;
        _overwriteArmed = false;
        _validatedRequest = null; _checkpoint = null; _space = null;
        _start.IsEnabled = _queue.IsEnabled = false;
        _queue.Content = "Añadir a la cola";
        _readiness.Text = "Comprobando medios…";
        _summary.Text = "Revisando los ajustes de salida…";
        var format = SelectedFormat;
        var wave = format == ExportFormat.Wav;
        var proRes = SequenceExportService.IsProRes(format);
        var size = OutputSize();
        _resolution.IsVisible = _resolutionLabel.IsVisible = !wave;
        _extension.Text = SequenceExportService.Extension(format);
        _recoverable.IsVisible = SequenceExportService.SupportsRecovery(format);
        _encoderLabel.IsVisible = _encoder.IsVisible = _qualityLabel.IsVisible = _quality.IsVisible =
            _advancedButton.IsVisible = !wave && !proRes;
        _advancedPanel.IsVisible = !wave && !proRes && _advanced;
        var selectedRange = SelectedRange();
        if (priorCheckpoint == null)
            _preview.SetSource(_currentPreview, selectedRange.DurationSeconds > 0 ? selectedRange :
                ExportTimeRange.Resolve(_sequence, false), locked: false, wave);
        Validation validation;
        try
        {
            if (!TryReadRequest(out var input, out var problem)) validation = new(null, problem, null);
            else
            {
                await Task.Delay(100, cancellation.Token);
                validation = await ValidateRequestAsync(input!, cancellation.Token);
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error) { validation = new(null, error.Message, null); }
        finally
        {
            if (ReferenceEquals(_validationCancellation, cancellation)) _validationCancellation = null;
            cancellation.Dispose();
        }
        if (_closed || version != _validationVersion) return;
        _checkpoint = validation.Checkpoint; _space = validation.Space;
        _range.IsEnabled = _offline.IsEnabled = _recoverable.IsEnabled = _checkpoint == null;
        if (_checkpoint is { } savedReference && validation.SavedPreview is { } savedPreview)
            _preview.SetSource(savedPreview, new(savedReference.StartSeconds, savedReference.EndSeconds), locked: true, audioOnly: false);
        else if (priorCheckpoint != null)
            _preview.SetSource(_currentPreview, selectedRange.DurationSeconds > 0 ? selectedRange :
                ExportTimeRange.Resolve(_sequence, false), locked: false, wave);
        var request = _validatedRequest = validation.Request;
        var issue = validation.Issue; var inspection = validation.Inspection;
        var ready = request != null;
        _start.IsEnabled = _queue.IsEnabled = ready;
        _start.Content = _checkpoint != null ? "Reanudar" :
            ready && File.Exists(request!.Path) ? "Reemplazar y exportar" : "Exportar";
        var warnings = inspection?.Warnings;
        var notes = warnings == null || warnings.Count == 0 ? "" :
            Environment.NewLine + string.Join(Environment.NewLine, warnings.Take(4).Select(warning =>
                $"{ExportMediaPlan.Timecode(warning.StartSeconds)}–{ExportMediaPlan.Timecode(warning.EndSeconds)} · " +
                $"{warning.ClipName} · {warning.Substitution switch { "proxy" or "web_preview" => "vista ligera", "silence" => "silencio", _ => "imagen omitida" }}")) +
            (warnings.Count > 4 ? $"{Environment.NewLine}y {warnings.Count - 4} tramo(s) más." : "");
        _readiness.Text = _checkpoint is { } saved
            ? $"Montaje guardado: {saved.ProjectName} · revisión {saved.Revision} · " +
                $"{saved.CompletedFrames} de {saved.TotalFrames} fotogramas en tramos terminados."
            : (ready ? "Listo para exportar" : issue) + notes;
        _readiness.Foreground = new SolidColorBrush(Color.Parse(ready && notes.Length == 0 ? "#A8D8B0" : "#FFAE91"));
        var duration = inspection == null ? selectedRange.DurationSeconds : inspection.EndSeconds - inspection.StartSeconds;
        var sizeMb = duration * ((double)(_videoRate.Value ?? 0) + new[] { 0.128, 0.192, 0.256, 0.320 }[Math.Clamp(_audioRate.SelectedIndex, 0, 3)]) / 8;
        _summary.Text = wave
            ? $"WAV PCM · 48 kHz · estéreo · duración {Math.Max(0, duration):0.##} s"
            : proRes
                ? $"MOV · {size.Width} × {size.Height} · {_sequence.Fps.Seconds:0.##} FPS · PCM estéreo · codificación CPU"
                : $"Salida: {size.Width} × {size.Height} · {_sequence.Fps.Seconds:0.##} FPS · " +
            $"{_videoRate.Value:0} Mbps · duración {Math.Max(0, duration):0.##} s · tamaño aproximado {Math.Max(0, sizeMb):0} MB";
        if (format == ExportFormat.ProRes4444)
            _summary.Text += Environment.NewLine + "Conserva la transparencia de las zonas sin fondo opaco.";
        if (_checkpoint is { } savedRange)
            _summary.Text = $"Se reanudará la exportación con su resolución y ajustes guardados" +
                (savedRange.Options.Width is { } sw ? $" · {sw} × {savedRange.Options.Height}" : "") +
                $". Rango {ExportMediaPlan.Timecode(savedRange.StartSeconds)}–{ExportMediaPlan.Timecode(savedRange.EndSeconds)}." +
                (savedRange.Options.AllowOffline ? " Se permiten medios sin conexión." : "");
        if (validation.PreparedVideo is { } coverage)
            _summary.Text += Environment.NewLine + $"Vídeo prerenderizado para este perfil: {coverage:P0}";
        if (_space != null) _summary.Text += Environment.NewLine + _space.Description;
    }

}
