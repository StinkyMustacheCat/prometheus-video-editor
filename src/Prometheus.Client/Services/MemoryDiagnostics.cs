using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Vortice.DXGI;
using static Vortice.DXGI.DXGI;

namespace Prometheus.Client.Services;

internal static class MemoryDiagnostics
{
    internal static bool Enabled { get; } = Environment.GetEnvironmentVariable("PROMETHEUS_O3_MEMORY_TRACE") == "1";
    private static int _videoSurfaces;
    private static int _groupSurfaces;
    private static int _importedImages;
    private static int _failedImageDisposals;
    private static int _cachedDrawings;
    private static long _cachedDrawingBytes;

    internal static void VideoOpened() => Interlocked.Increment(ref _videoSurfaces);
    internal static void VideoClosed() => Interlocked.Decrement(ref _videoSurfaces);
    internal static void GroupOpened() => Interlocked.Increment(ref _groupSurfaces);
    internal static void GroupClosed() => Interlocked.Decrement(ref _groupSurfaces);
    internal static void ImageImported() { if (Enabled) Interlocked.Increment(ref _importedImages); }
    internal static void ImageDisposed() { if (Enabled) Interlocked.Decrement(ref _importedImages); }
    internal static void ImageDisposalFailed() { if (Enabled) Interlocked.Increment(ref _failedImageDisposals); }
    internal static void DrawingCached(long bytes)
    {
        if (!Enabled) return;
        Interlocked.Increment(ref _cachedDrawings);
        Interlocked.Add(ref _cachedDrawingBytes, bytes);
    }
    internal static void DrawingRemoved(long bytes)
    {
        if (!Enabled) return;
        Interlocked.Decrement(ref _cachedDrawings);
        Interlocked.Add(ref _cachedDrawingBytes, -bytes);
    }

    internal static object Describe()
    {
        using var process = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        var adapters = new List<object>();
        string? dxgiError = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var factory = CreateDXGIFactory1<IDXGIFactory1>();
                for (uint index = 0; factory.EnumAdapters1(index, out var adapter).Success; index++)
                {
                    using (adapter)
                    {
                        if ((adapter.Description1.Flags & AdapterFlags.Software) != 0) continue;
                        using var extended = adapter.QueryInterface<IDXGIAdapter3>();
                        var local = extended.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                        var shared = extended.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal);
                        adapters.Add(new { name = adapter.Description1.Description.TrimEnd('\0'),
                            local_bytes = local.CurrentUsage, nonlocal_bytes = shared.CurrentUsage });
                    }
                }
            }
            catch (Exception error) { dxgiError = error.Message; }
        }
        return new { enabled = true, managed_bytes = GC.GetTotalMemory(false), gc_heap_bytes = gc.HeapSizeBytes,
            gc_committed_bytes = gc.TotalCommittedBytes, gc_fragmented_bytes = gc.FragmentedBytes,
            gc_gen2 = GC.CollectionCount(2), private_bytes = process.PrivateMemorySize64,
            working_set_bytes = process.WorkingSet64, handles = process.HandleCount,
            active_video_surfaces = Volatile.Read(ref _videoSurfaces), active_group_surfaces = Volatile.Read(ref _groupSurfaces),
            imported_images = Volatile.Read(ref _importedImages), failed_image_disposals = Volatile.Read(ref _failedImageDisposals),
            cached_drawings = Volatile.Read(ref _cachedDrawings), cached_drawing_bytes = Interlocked.Read(ref _cachedDrawingBytes),
            adapters, dxgi_error = dxgiError };
    }
}
