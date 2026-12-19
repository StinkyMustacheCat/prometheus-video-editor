using System;
using System.Diagnostics;
using System.Linq;

namespace Prometheus.Client.Services;

internal static class HardwareOptimizationProfile
{
    private static readonly string[] ApuFlags =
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

    private static readonly string[] NvidiaFlags =
    [
        "PROMETHEUS_O1_RAW_PIPE",
        "PROMETHEUS_O1_SOFTWARE_PLAYBACK",
        "PROMETHEUS_O1_SOFTWARE_FALLBACK_SCALE",
        "PROMETHEUS_O1_PENDING_SEEK_RECOVERY",
        "PROMETHEUS_O2_NATIVE_STALL_FALLBACK",
        "PROMETHEUS_O2_GROUP_TARGET_REUSE",
        "PROMETHEUS_O2_SKIP_NEUTRAL_GROUP_EFFECT",
        "PROMETHEUS_O3_LAZY_GROUP_TEXTURES",
        "PROMETHEUS_O3_GROUP_ONLY_PRESENTATION",
        "PROMETHEUS_O3_CACHE_BUDGET",
        "PROMETHEUS_O3_REUSE_DRAWING_SURFACES"
    ];

    private static bool _applied;
    private static string _reason = "Sin aplicar";
    private static string _profile = "none";

    internal static bool IsApuEligible(ProcessingHardwareSnapshot hardware) =>
        hardware.Error == null &&
        hardware.Composition is { Amd: true, UnifiedMemory: true, D3D11: true, Software: false } &&
        hardware.UsableRamBytes is > 0 and <= (16UL << 30) &&
        hardware.Adapters.Count(adapter => !adapter.Software) == 1;

    internal static bool IsNvidiaEligible(ProcessingHardwareSnapshot hardware) =>
        hardware.Error == null &&
        hardware.Composition is { Nvidia: true, UnifiedMemory: false, D3D11: true, Software: false,
            DedicatedBytes: >= (8UL << 30) } &&
        hardware.UsableRamBytes >= (16UL << 30) && hardware.LogicalProcessors >= 8 &&
        hardware.Adapters.Count(adapter => !adapter.Software) == 1;

    internal static void Apply()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var hardware = ProcessingService.Hardware;
            if (IsApuEligible(hardware))
                ApplyFlags(ApuFlags, "PROMETHEUS_APU_OPTIMIZATIONS", "amd-uma",
                    "AMD UMA con memoria física utilizable limitada");
            else if (IsNvidiaEligible(hardware))
                ApplyFlags(NvidiaFlags, "PROMETHEUS_NVIDIA_OPTIMIZATIONS", "nvidia-dedicated",
                    "NVIDIA dedicada con memoria y CPU suficientes");
            else
                _reason = "Hardware fuera de los perfiles automáticos verificados";
        }
        catch (Exception error)
        {
            _reason = "Inventario no disponible";
            Trace.TraceWarning("Hardware optimization profile: {0}", error.Message);
        }
    }

    private static void ApplyFlags(string[] flags, string toggle, string profile, string reason)
    {
        if (Environment.GetEnvironmentVariable(toggle) == "0")
        {
            _reason = "Perfil automático deshabilitado";
            return;
        }
        foreach (var flag in flags)
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(flag)))
                Environment.SetEnvironmentVariable(flag, "1");
        _applied = true;
        _profile = profile;
        _reason = reason;
    }

    internal static object Describe() => new
    {
        applied = _applied,
        reason = _reason,
        profile = _profile,
        flags = ApuFlags.ToDictionary(flag => flag, flag => Environment.GetEnvironmentVariable(flag) == "1" ? "1" : "0"),
        additional_flags = NvidiaFlags.Except(ApuFlags).ToDictionary(flag => flag,
            flag => Environment.GetEnvironmentVariable(flag) == "1" ? "1" : "0")
    };
}
