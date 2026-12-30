using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Prometheus.Common.Persistence;

public static class PortablePaths
{
    public static string? PortableDirectory
    {
        get
        {
            var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            if (File.Exists(Path.Combine(folder, "Launch-Portable.ps1"))) return folder;
            var parent = Path.GetDirectoryName(folder);
            if (parent != null && File.Exists(Path.Combine(parent, "Launch-Portable.ps1"))) return parent;
            return null;
        }
    }

    public static string? ProfileRoot =>
        PortableDirectory is { } portable ? Path.Combine(portable, "Perfil") :
        Environment.GetEnvironmentVariable("PROMETHEUS_PROFILE_ROOT") is { Length: > 0 } configured
            ? Path.GetFullPath(configured) : null;

    public static string DataDirectory => ProfileRoot is { } root
        ? Path.Combine(root, "Local", "Prometheus")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prometheus");

    public static string McpPipeName
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("PROMETHEUS_MCP_PIPE_NAME");
            if (PortableDirectory is not { } portable)
                return !string.IsNullOrWhiteSpace(configured) ? configured : "PrometheusV32-Mcp-" + Environment.UserName;
            var normalized = Path.GetFullPath(portable).ToUpperInvariant();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
            return "Prometheus-4-" + hash[..24];
        }
    }

    public static void Initialize()
    {
        if (ProfileRoot is not { } root) return;
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("PROMETHEUS_PROFILE_ROOT", root);
        if (PortableDirectory is { } portable)
        {
            Environment.SetEnvironmentVariable("PROMETHEUS_RUNTIME_ROOT", Path.Combine(portable, "Runtime"));
            // Keep hardware switches, but never let inherited paths select executable code or another profile.
            foreach (var name in new[] { "PROMETHEUS_SAM2_ROOT", "PROMETHEUS_SAM2_PYTHON", "PROMETHEUS_SAM2_SCRIPT",
                         "PROMETHEUS_SAM2_TRACK_SCRIPT", "PROMETHEUS_WHISPER_ROOT", "PROMETHEUS_WHISPER_PYTHON",
                         "PROMETHEUS_WHISPER_SCRIPT", "PROMETHEUS_FFMPEG", "PROMETHEUS_FFPROBE", "PROMETHEUS_YTDLP",
                         "PROMETHEUS_MCP_PIPE_NAME", "PYTHONHOME", "PYTHONPATH", "NODE_OPTIONS", "NODE_PATH" })
                Environment.SetEnvironmentVariable(name, null);
        }

        foreach (var item in new (string Name, string Folder)[]
        {
            ("LOCALAPPDATA", "Local"), ("APPDATA", "Roaming"), ("TEMP", "Temp"), ("TMP", "Temp"),
            ("PROMETHEUS_RECOVERY_ROOT", "Recuperacion"), ("PROMETHEUS_EXPORT_QUEUE_ROOT", "Cola"),
            ("PROMETHEUS_PRERENDER_CACHE_ROOT", "Prerender"), ("PROMETHEUS_PREVIEW_PROXY_ROOT", "Proxies"),
            ("PROMETHEUS_WAVEFORM_CACHE", "Ondas"), ("PROMETHEUS_LEGACY_WAVEFORM_CACHE", "Ondas"),
            ("PROMETHEUS_THUMBNAIL_CACHE_ROOT", "Miniaturas"), ("PROMETHEUS_AUTH_TEMP", "Autenticacion")
        })
        {
            var path = Path.Combine(root, item.Folder);
            Directory.CreateDirectory(path);
            if (PortableDirectory != null || item.Name is "LOCALAPPDATA" or "APPDATA" or "TEMP" or "TMP")
                Environment.SetEnvironmentVariable(item.Name, path);
            else SetDefault(item.Name, path);
        }

        foreach (var item in new (string Name, string File)[]
        {
            ("PROMETHEUS_PREVIEW_SETTINGS", "preview.json"),
            ("PROMETHEUS_PRERENDER_SETTINGS_PATH", "prerender.json"),
            ("PROMETHEUS_PROCESSING_SETTINGS_PATH", "procesamiento.json"),
            ("PROMETHEUS_RECENT_PROJECTS", "recientes.json"),
            ("PROMETHEUS_WEB_SETTINGS", "web.json")
        })
        {
            var path = Path.Combine(root, item.File);
            if (PortableDirectory != null) Environment.SetEnvironmentVariable(item.Name, path);
            else SetDefault(item.Name, path);
        }

        Environment.SetEnvironmentVariable("PROMETHEUS_RECOVERY_INCLUDE_LEGACY", "0");
        Environment.SetEnvironmentVariable("PYTHONDONTWRITEBYTECODE", "1");
        Directory.CreateDirectory(DataDirectory);
    }

    private static void SetDefault(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
            Environment.SetEnvironmentVariable(name, value);
    }
}
