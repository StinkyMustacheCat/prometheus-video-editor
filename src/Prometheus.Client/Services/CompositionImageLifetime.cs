using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;

namespace Prometheus.Client.Services;

internal static class CompositionImageLifetime
{
    internal static void Release(ICompositionImportedGpuImage? image, Task pendingPresentation)
    {
        if (image != null) _ = ReleaseAfterPresentationAsync(image, pendingPresentation);
    }

    private static async Task ReleaseAfterPresentationAsync(ICompositionImportedGpuImage image, Task pendingPresentation)
    {
        // The consumer owns the texture until the presentation finishes. A failed
        // presentation must also release its imported object.
        try { await pendingPresentation.ConfigureAwait(false); }
        catch (Exception error) { Trace.TraceWarning("Pending GPU presentation ended: {0}", error.Message); }
        try
        {
            if (Dispatcher.UIThread.CheckAccess()) await DisposeImageAsync(image);
            else Dispatcher.UIThread.Post(() => _ = DisposeImageAsync(image));
        }
        catch (Exception error) { MemoryDiagnostics.ImageDisposalFailed(); Trace.TraceError("Could not queue GPU image disposal: {0}", error.Message); }
    }

    private static async Task DisposeImageAsync(ICompositionImportedGpuImage image)
    {
        try { await image.DisposeAsync(); MemoryDiagnostics.ImageDisposed(); }
        catch (Exception error) { MemoryDiagnostics.ImageDisposalFailed(); Trace.TraceError("Could not dispose GPU image: {0}", error.Message); }
    }
}
