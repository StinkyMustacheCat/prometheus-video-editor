using Avalonia;
using System;
using Prometheus.Client.Services;

namespace Prometheus.Client;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        try { Prometheus.Common.Persistence.PortablePaths.Initialize(); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            var message = $"Prometheus no puede preparar su perfil en «{Prometheus.Common.Persistence.PortablePaths.ProfileRoot}». {error.Message}";
            Console.Error.WriteLine(message);
            if (OperatingSystem.IsWindows() && args.Length == 0)
                ShowStartupError(IntPtr.Zero, message, "Prometheus", 0x10);
            return 1;
        }
        if (args is [RecoverableExport.WorkerFlag, var folder, var mode])
            return RecoverableExport.WorkerEntry(folder, mode == "overwrite");
        if (args is ["--portable-diagnostics"])
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                portable = Prometheus.Common.Persistence.PortablePaths.PortableDirectory,
                profile = Prometheus.Common.Persistence.PortablePaths.ProfileRoot,
                pipe = Prometheus.Common.Persistence.PortablePaths.McpPipeName,
                runtime = RuntimeDependencies.Describe(),
                temp = System.IO.Path.GetTempPath(),
                recovery = Environment.GetEnvironmentVariable("PROMETHEUS_RECOVERY_ROOT"),
                webSettings = Environment.GetEnvironmentVariable("PROMETHEUS_WEB_SETTINGS")
            }));
            return 0;
        }
        if (args is ["--graphics-diagnostics", var report])
            return GraphicsDiagnostics.Write(report);
        HardwareOptimizationProfile.Apply();
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "MessageBoxW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int ShowStartupError(IntPtr window, string text, string caption, uint type);

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
        // Opt-in low-latency window presentation. Preserve the standard fallback order
        // if the platform cannot create the DXGI swapchain.
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("PROMETHEUS_O2_PRESENTATION_DXGI") == "1")
            builder.With(new Win32PlatformOptions
            {
                CompositionMode = [Win32CompositionMode.LowLatencyDxgiSwapChain, Win32CompositionMode.WinUIComposition,
                    Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface]
            });
        return builder;
    }
}
