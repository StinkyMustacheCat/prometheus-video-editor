using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Prometheus.Core.Model;
using Prometheus.Core.Timeline;
using Prometheus.Graphics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Vortice.Direct3D11.D3D11;

namespace Prometheus.Client.Services;

internal sealed record PreviewPerformanceSample(int Width, int Height, int Frames, double P95Milliseconds);
internal sealed record PreviewPerformanceRecommendation(int QualityIndex, int RefreshIndex)
{
    internal string Label => $"{PreviewUserSettings.QualityLabels[QualityIndex]} · {PreviewUserSettings.RefreshRates[RefreshIndex]} FPS";
}
internal sealed record PreviewPerformanceResult(string Adapter, IReadOnlyList<PreviewPerformanceSample> Samples,
    PreviewPerformanceRecommendation? Recommendation);

internal static class PreviewPerformanceTest
{
    private const int SampleCount = 24;
    private static readonly (int Width, int Height)[] Sizes = [(1920, 1080), (640, 360), (320, 180)];

    internal static PreviewPerformanceResult Run(long? expectedAdapter, IProgress<string>? progress,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out var device, out _, out var context).CheckError();
        using (device)
        using (context)
        {
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            dxgi.GetAdapter(out var adapter).CheckError();
            using var inputAdapter = adapter;
            var description = inputAdapter.Description;
            if (expectedAdapter.HasValue && description.Luid != expectedAdapter.Value)
                throw new InvalidOperationException("La GPU de la prueba difiere de la del monitor. Actualiza la detección y vuelve a intentarlo.");

            var samples = new List<PreviewPerformanceSample>();
            foreach (var (width, height) in Sizes)
            {
                cancellation.ThrowIfCancellationRequested();
                progress?.Report($"Midiendo composición a {width} × {height}…");
                samples.Add(Measure(device, context, description.Luid, width, height, cancellation));
            }
            cancellation.ThrowIfCancellationRequested();
            return new(description.Description.TrimEnd('\0'), samples.AsReadOnly(), Recommend(samples));
        }
    }

    private static PreviewPerformanceSample Measure(ID3D11Device device, ID3D11DeviceContext context,
        long adapter, int width, int height, CancellationToken cancellation)
    {
        using var surface = new GpuGroupSurface(width, height, observeAdapter: false);
        if (surface.Adapter.Luid != adapter)
            throw new InvalidOperationException("Windows cambió la GPU durante la prueba. Vuelve a intentarlo.");

        using var background = new Input(device, context, width, height, new Color4(.3f, .35f, .5f, 1));
        using var overlay = new Input(device, context, width, height, new Color4(.25f, .08f, .12f, .5f));
        using var accent = new Input(device, context, width, height, new Color4(.12f, .3f, .15f, .6f));
        var group = new Clip { Id = "group" };
        GpuFilterEffect.Add(group, GpuFilterEffect.BlurId);
        var bottom = new Clip { Id = "bottom" };
        var middle = new Clip { Id = "middle", Visual = new ClipVisualState { Opacity = .65, RotationDegrees = 8 } };
        var top = new Clip { Id = "top", Visual = new ClipVisualState { PositionX = .12, ScaleX = .65, ScaleY = .7 } };
        var track = new Track { Kind = "video" };
        var nodes = NestedRenderTree.Build([
            new(bottom, track, 0, 0, [], [], [0]),
            new(middle, track, 0, 0, [group], [0], [1, 0]),
            new(top, track, 0, 0, [group], [0], [1, 1])
        ]);
        GpuFrameReference? Source(string id) => id == bottom.Id ? background.Frame : id == middle.Id ? overlay.Frame : accent.Frame;

        using var completionDevice = surface.GetCompletionDevice();
        using var completion = new AutoResetEvent(false);
        WaitHandle[] signals = [completion, cancellation.WaitHandle];
        void RenderFrame()
        {
            surface.Render(nodes, Source, 0, cancellation);
            completionDevice.EnqueueSetEvent(completion.SafeWaitHandle.DangerousGetHandle());
            var signal = WaitHandle.WaitAny(signals, TimeSpan.FromSeconds(1));
            cancellation.ThrowIfCancellationRequested();
            if (signal == WaitHandle.WaitTimeout)
                throw new TimeoutException("La GPU tardó demasiado en completar un fotograma de prueba.");
        }

        for (var warmup = 0; warmup < 5; warmup++)
            RenderFrame();
        var intervals = new List<double>(SampleCount);
        var window = Stopwatch.GetTimestamp();
        for (var frame = 0; frame < SampleCount; frame++)
        {
            var started = Stopwatch.GetTimestamp();
            RenderFrame();
            intervals.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (Stopwatch.GetElapsedTime(window) >= TimeSpan.FromSeconds(1.5)) break;
        }
        intervals.Sort();
        return new(width, height, intervals.Count, intervals[(int)Math.Ceiling(intervals.Count * .95) - 1]);
    }

    internal static PreviewPerformanceRecommendation? Recommend(IReadOnlyList<PreviewPerformanceSample> samples)
    {
        // Leave half a frame for decoding, UI, audio and any other media in the project.
        bool Fits(int width, int fps) => samples.Any(sample =>
            sample.Width == width && sample.Frames == SampleCount && sample.P95Milliseconds <= 500d / fps);

        if (Fits(1920, 60)) return new(PreviewUserSettings.AutoQualityIndex, 2);
        if (Fits(1920, 30)) return new(PreviewUserSettings.AutoQualityIndex, 1);
        if (Fits(640, 30)) return new(1, 1);
        if (Fits(320, 30)) return new(0, 1);
        if (Fits(640, 15)) return new(1, 0);
        if (Fits(320, 15)) return new(0, 0);
        return null;
    }

    private sealed class Input : IDisposable
    {
        private readonly ID3D11Texture2D _texture;
        internal GpuFrameReference Frame { get; }

        internal Input(ID3D11Device device, ID3D11DeviceContext context, int width, int height, Color4 color)
        {
            _texture = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm,
                (uint)width, (uint)height, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource,
                miscFlags: ResourceOptionFlags.SharedKeyedMutex));
            try
            {
                using var target = device.CreateRenderTargetView(_texture);
                using var mutex = _texture.QueryInterface<IDXGIKeyedMutex>();
                using var resource = _texture.QueryInterface<IDXGIResource>();
                GpuTextureSync.Acquire(mutex, 0);
                try
                {
                    context.ClearRenderTargetView(target, color);
                    context.Flush();
                }
                finally { mutex.ReleaseSync(0); }
                Frame = new(resource.SharedHandle, width, height, 0, 1, true);
            }
            catch
            {
                _texture.Dispose();
                throw;
            }
        }

        public void Dispose() => _texture.Dispose();
    }
}
