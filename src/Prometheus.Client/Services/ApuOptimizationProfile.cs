using System;
using System.Diagnostics;
using System.Linq;

namespace Prometheus.Client.Services;

internal static class ApuOptimizationProfile
{
    private static readonly string[] Flags =
    [
        "PROMETHEUS_O1_POLL_DURING_PRESENTATION",
        "PROMETHEUS_O1_RAW_PIPE",
        "PROMETHEUS_O1_SOFTWARE_PLAYBACK",
        "PROMETHEUS_O1_SOFTWARE_FALLBACK_SCALE",
        "PROMETHEUS_O2_GROUP_TARGET_REUSE",
        "PROMETHEUS_O2_SKIP_NEUTRAL_GROUP_EFFECT",
        "PROMETHEUS_O2_PRESENTATION_DXGI",
        "PROMETHEUS_O3_LAZY_GROUP_TEXTURES",
        "PROMETHEUS_O3_GROUP_ONLY_PRESENTATION",
        "PROMETHEUS_O3_CACHE_BUDGET",
        "PROMETHEUS_O3_REUSE_DRAWING_SURFACES"
    ];

    private static bool _applied;
    private static string _reason = "Sin aplicar";

    internal static bool IsEligible(ProcessingHardwareSnapshot hardware) =>
        hardware.Error == null &&
        hardware.Composition is { Amd: true, UnifiedMemory: true, D3D11: true, Software: false } &&
        hardware.UsableRamBytes is > 0 and <= (16UL << 30) &&
        hardware.Adapters.Count(adapter => !adapter.Software) == 1;

    internal static void Apply()
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("PROMETHEUS_APU_OPTIMIZATIONS") == "0")
        {
            _reason = "Perfil automático deshabilitado";
            return;
        }

        try
        {
            if (!IsEligible(ProcessingService.Hardware))
            {
                _reason = "Hardware fuera del perfil AMD UMA";
                return;
            }

            foreach (var flag in Flags)
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(flag)))
                    Environment.SetEnvironmentVariable(flag, "1");

            _applied = true;
            _reason = "AMD UMA con memoria física utilizable limitada";
        }
        catch (Exception error)
        {
            _reason = "Inventario no disponible";
            Trace.TraceWarning("APU optimization profile: {0}", error.Message);
        }
    }

    internal static object Describe() => new
    {
        applied = _applied,
        reason = _reason,
        flags = Flags.ToDictionary(flag => flag, flag => Environment.GetEnvironmentVariable(flag) == "1" ? "1" : "0")
    };
}
