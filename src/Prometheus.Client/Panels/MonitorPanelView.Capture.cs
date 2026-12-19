using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Timeline;
using SkiaSharp;

namespace Prometheus.Client.Panels;

public partial class MonitorPanelView
{
    private enum CaptureAction { Save, Copy, AddToMedia, Overlay, Insert }
    private bool _captureBusy;

    private async Task CaptureFrameAsync(CaptureAction action = CaptureAction.Save)
    {
        if (_captureBusy) return;
        _captureBusy = true;
        CaptureFrameButton.IsEnabled = false;
        CaptureFrameButton.Content = "Preparando…";
        try
        {
            var controller = ProjectController.Instance ?? throw new InvalidOperationException("No hay proyecto abierto.");
            var project = controller.CurrentProject;
            var sequence = project.ActiveSequence ?? throw new InvalidOperationException("No hay montaje activo.");
            _transport?.Pause();
            var time = _transport?.PositionSeconds ?? _requestedTime;
            controller.ReportStatus("Preparando captura del fotograma…");
            var jpeg = action == CaptureAction.Save && _captureSettings.Format == "jpg";
            var background = !jpeg && _captureSettings.TransparentBackground
                ? SKColors.Transparent : _captureSettings.OpaqueColor;
            using var frame = await RenderExactFrameAsync(time, requireVisual: true, background);
            var bytes = await EncodeCaptureAsync(frame, jpeg);
            if (action == CaptureAction.Copy)
            {
                var owner = TopLevel.GetTopLevel(this)
                    ?? throw new InvalidOperationException("No hay portapapeles disponible.");
                await FrameClipboard.CopyAsync(owner, frame, bytes);
                controller.ReportStatus("Fotograma copiado al portapapeles");
                return;
            }
            if (action != CaptureAction.Save)
            {
                await StoreCapturedMediaAsync(controller, project.Id, sequence.Id, time, sequence.Fps.Seconds, bytes, action);
                return;
            }
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider
                ?? throw new InvalidOperationException("No hay selector de archivos disponible.");
            var timecode = TimelinePanelView.FormatTimecode(time, sequence.Fps.Seconds).Replace(':', '-');
            var safeName = ExportPresentation.SafeFileName($"{project.Name.Trim()}-{sequence.Name.Trim()}-{timecode}");
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Guardar fotograma de previsualización",
                SuggestedFileName = $"{safeName}.{(jpeg ? "jpg" : "png")}",
                DefaultExtension = jpeg ? "jpg" : "png",
                FileTypeChoices = jpeg
                    ? [new FilePickerFileType("Imagen JPEG") { Patterns = ["*.jpg", "*.jpeg"] }]
                    : [new FilePickerFileType("Imagen PNG") { Patterns = ["*.png"] }]
            });
            if (file == null) return;
            await using var output = await file.OpenWriteAsync();
            if (output.CanSeek) output.SetLength(0);
            await output.WriteAsync(bytes);
            controller.ReportStatus($"Fotograma guardado: {file.Name} ({sequence.Width}×{sequence.Height})");
        }
        catch (Exception ex)
        {
            ProjectController.Instance?.ReportStatus("Captura: " + ex.Message);
            PreviewMessage.Text = "Captura: " + ex.Message;
        }
        finally
        {
            CaptureFrameButton.IsEnabled = true;
            CaptureFrameButton.Content = "Capturar ▾";
            _captureBusy = false;
        }
    }

    internal async Task<SKBitmap> RenderExactFrameAsync(double time, bool requireVisual = false,
        SKColor? background = null, CancellationToken cancellation = default)
    {
        var controller = ProjectController.Instance ?? throw new InvalidOperationException("No hay proyecto abierto.");
        var project = controller.CurrentProject;
        var sequence = project.ActiveSequence ?? throw new InvalidOperationException("No hay montaje activo.");
        var plan = SubtitleRenderPlan.At(project, time, "video");
        if (requireVisual && plan.Count == 0)
            throw new InvalidOperationException("Sitúa el lector sobre un medio visual para capturar.");
        if (plan.Count == 0)
            return GpuCaptureComposer.Compose(sequence.Width, sequence.Height, [], background);
        // The automatic monitor may still be replacing its readers after a pause.
        // An exact capture can render directly from the original montage.
        if (UsesAutoPreview)
            return await RenderOriginalCaptureAsync(controller, project, sequence, time, background, cancellation);

        var tolerance = 0.5 / Math.Max(1, sequence.Fps.Seconds);
        var ready = false;
        for (var attempt = 0; attempt < 150; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!_busy) ShowTime(time);
            await Task.Delay(40, cancellation);
            ready = !_busy && !_compositeIncomplete && Math.Abs(_displayedTime - time) <= tolerance;
            if (ready) break;
        }
        if (!ready) throw new InvalidOperationException("El fotograma no estuvo listo después de 6 segundos.");
        if (controller.CurrentProject.Id != project.Id || controller.CurrentProject.ActiveSequenceId != sequence.Id)
            throw new InvalidOperationException("El montaje cambió durante el render.");

        var bitmaps = new List<SKBitmap>();
        try
        {
            var layers = new List<GpuCaptureComposer.Layer>();
            if (_groupLayer != null && _groupLayer.Visual.Opacity > 0)
            {
                if (_groupLayer.Gpu.Width != sequence.Width || _groupLayer.Gpu.Height != sequence.Height)
                    return await RenderOriginalCaptureAsync(controller, project, sequence, time, background, cancellation);
                var source = _groupLayer.Gpu.ReadbackBitmap();
                bitmaps.Add(source);
                layers.Add(new GpuCaptureComposer.Layer(source, new ClipVisualState()));
            }
            else if (NestedLayerHost.IsVisible)
            {
                var valid = plan.Select(layer => (Layer: layer,
                        Path: TextMediaService.Resolve(project, layer.Clip)))
                    .Where(item => !string.IsNullOrWhiteSpace(item.Path) && File.Exists(item.Path)).ToList();
                if (valid.Count != _nestedLayers.Count || _nestedLayers.Any(layer => layer.Failed))
                    throw new InvalidOperationException("Una capa aún no está lista para capturar.");
                foreach (var entry in _nestedLayers.OrderBy(layer => layer.SourceIndex))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (entry.Gpu == null || !entry.Gpu.TryGetCurrentFrame(out _))
                        throw new InvalidOperationException("Una capa aún no tiene fotograma.");
                    var source = entry.Gpu.ReadbackBitmap();
                    bitmaps.Add(source);
                    var planned = valid[entry.SourceIndex].Layer;
                    layers.Add(new GpuCaptureComposer.Layer(source,
                        DynamicMotionEffect.Evaluate(planned.Clip, planned.LocalTimelineSeconds)));
                }
            }
            else
            {
                var layer = plan[^1];
                var path = TextMediaService.Resolve(project, layer.Clip);
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    var source = await DecodeFallbackCaptureAsync(path, layer.SourceSeconds);
                    bitmaps.Add(source);
                    layers.Add(new GpuCaptureComposer.Layer(source,
                        DynamicMotionEffect.Evaluate(layer.Clip, layer.LocalTimelineSeconds)));
                }
            }
            return GpuCaptureComposer.Compose(sequence.Width, sequence.Height, layers, background);
        }
        finally { foreach (var bitmap in bitmaps) bitmap.Dispose(); }
    }

    private static async Task<SKBitmap> RenderOriginalCaptureAsync(ProjectController controller, Project project,
        Sequence sequence, double time, SKColor? background, CancellationToken cancellation)
    {
        var snapshot = Prometheus.Core.Storage.ProjectStore.Clone(project);
        var resourcePath = controller.ResourceProjectPath;
        var bitmap = await Task.Run(async () =>
        {
            using var renderer = new GpuExportFrameRenderer(snapshot, resourcePath);
            await renderer.RenderAsync(time, cancellation);
            using var source = renderer.Readback();
            return GpuCaptureComposer.Compose(sequence.Width, sequence.Height,
                [new GpuCaptureComposer.Layer(source, new ClipVisualState())], background);
        }, cancellation);
        if (ReferenceEquals(controller.CurrentProject, project)) return bitmap;
        bitmap.Dispose();
        throw new InvalidOperationException("El proyecto cambió durante la captura.");
    }

    private static Task<byte[]> EncodeCaptureAsync(SKBitmap frame, bool jpeg = false) => Task.Run(() =>
    {
        using var image = SKImage.FromBitmap(frame);
        using var encoded = image.Encode(jpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, jpeg ? 95 : 100)
            ?? throw new InvalidOperationException("No se pudo codificar la captura.");
        return encoded.ToArray();
    });

    internal static async Task<object> CaptureForMcpAsync(ProjectController controller, string mode, double? atSeconds,
        string? outputPath, string? background, bool overwrite, CancellationToken cancellation)
    {
        if (mode is not ("save_png" or "save_jpeg" or "add_to_media" or "insert" or "overlay"))
            throw new ArgumentException("Modo de captura desconocido.");
        var jpeg = mode == "save_jpeg";
        var color = SKColors.Black;
        if (background == "transparent" && !jpeg) color = SKColors.Transparent;
        else if (background != null && (!SKColor.TryParse(background, out color) || color.Alpha != 255))
            throw new ArgumentException("background debe ser #RRGGBB o transparent para PNG.");
        var project = controller.CurrentProject;
        var sequence = project.ActiveSequence ?? throw new InvalidOperationException("No hay montaje activo");
        var time = atSeconds ?? controller.Transport.PositionSeconds;
        if (!double.IsFinite(time) || time < 0 || time > sequence.DurationSeconds)
            throw new ArgumentOutOfRangeException(nameof(atSeconds));
        controller.Transport.Pause();
        using var frame = SubtitleRenderPlan.At(project, time, "video").Count == 0
            ? GpuCaptureComposer.Compose(sequence.Width, sequence.Height, [], color)
            : await RenderOriginalCaptureAsync(controller, project, sequence, time, color, cancellation);
        var bytes = await EncodeCaptureAsync(frame, jpeg);
        cancellation.ThrowIfCancellationRequested();
        if (mode is "save_png" or "save_jpeg")
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Prometheus", "CapturedFrames", project.Id);
            var path = outputPath == null ? Path.Combine(folder,
                "Fotograma-" + Guid.NewGuid().ToString("N") + (jpeg ? ".jpg" : ".png")) : Path.GetFullPath(outputPath);
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (jpeg ? extension is not (".jpg" or ".jpeg") : extension != ".png")
                throw new ArgumentException("La extensión de output_path debe coincidir con el formato.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var output = new FileStream(path, overwrite ? FileMode.Create : FileMode.CreateNew);
            await output.WriteAsync(bytes, cancellation);
            controller.RecordAction("Capturar fotograma", path);
            return new { mode, output_path = path, width = frame.Width, height = frame.Height, at_seconds = time };
        }
        var action = mode switch
        {
            "add_to_media" => CaptureAction.AddToMedia,
            "insert" => CaptureAction.Insert,
            _ => CaptureAction.Overlay
        };
        var id = await StoreCapturedMediaAsync(controller, project.Id, sequence.Id, time,
            sequence.Fps.Seconds, bytes, action);
        return new { mode, id, at_seconds = time };
    }

    private static async Task<string> StoreCapturedMediaAsync(ProjectController controller, string projectId,
        string sequenceId, double time, double fps, byte[] bytes, CaptureAction action)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Prometheus", "CapturedFrames", projectId);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "Fotograma-" + Guid.NewGuid().ToString("N") + ".png");
        var committed = false;
        try
        {
            await File.WriteAllBytesAsync(path, bytes);
            var asset = await LocalMediaService.ProbeAsync(path);
            asset.Name = "Fotograma " + TimelinePanelView.FormatTimecode(time, fps);
            if (controller.CurrentProject.Id != projectId || controller.CurrentProject.ActiveSequenceId != sequenceId)
                throw new InvalidOperationException("El montaje cambió durante la captura.");
            string? placedId = null;
            controller.UndoRedo.Commit(project =>
            {
                if (action == CaptureAction.AddToMedia) project.Assets.Add(asset);
                else if (action == CaptureAction.Overlay)
                    placedId = CapturedFramePlacement.Overlay(project, asset, time).Id;
                else placedId = CapturedFramePlacement.Insert(project, asset, time).Id;
            }, "Capturar fotograma");
            committed = true;
            if (placedId != null) controller.SetSelectedClip(placedId);
            controller.ReportStatus(action switch
            {
                CaptureAction.AddToMedia => "Fotograma añadido a Medios",
                CaptureAction.Overlay => "Fotograma superpuesto en una pista libre",
                _ => "Fotograma incrustado; contenido posterior desplazado"
            });
            return placedId ?? asset.Id;
        }
        finally { if (!committed && File.Exists(path)) File.Delete(path); }
    }

    private static async Task<SKBitmap> DecodeFallbackCaptureAsync(string path, double seconds)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo(LocalMediaService.Tool("ffmpeg"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        }};
        foreach (var arg in new[] { "-v", "error", "-ss", seconds.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
                     "-i", path, "-frames:v", "1", "-f", "image2pipe", "-vcodec", "png", "pipe:1" })
            process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        using var buffer = new MemoryStream();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.BaseStream.CopyToAsync(buffer);
        await process.WaitForExitAsync();
        var error = await stderr;
        if (process.ExitCode != 0 || buffer.Length == 0) throw new InvalidOperationException(error.Trim());
        buffer.Position = 0;
        return SKBitmap.Decode(buffer) ?? throw new InvalidOperationException("No se pudo leer el fotograma.");
    }
}
