using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace Prometheus.Client.Services;

internal sealed record ExportFollowUp(bool Reveal = false, bool Play = false, bool ReviewCleanup = false, bool ShowReview = false);
internal sealed record ExportFollowUpResult(string Reveal, string Play, string Cleanup, string? RevealError = null, string? PlayError = null);

internal static class ExportFollowUpActions
{
    internal static ExportFollowUpResult Run(string output, ExportFollowUp requested, bool correctProject,
        Action<string>? reveal = null, Action<string>? play = null)
    {
        var exists = OutputAvailable(output);
        var (revealState, revealError) = RunOne(requested.Reveal, reveal ?? Reveal);
        var (playState, playError) = RunOne(requested.Play, play ?? Play);
        var cleanup = !requested.ReviewCleanup ? "not_requested" : !exists ? "output_missing" :
            correctProject ? "ready" : "project_required";
        return new(revealState, playState, cleanup, revealError, playError);

        (string Status, string? Error) RunOne(bool enabled, Action<string> action)
        {
            if (!enabled) return ("not_requested", null);
            if (!exists) return ("output_missing", null);
            try { action(output); return ("opened", null); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or
                InvalidOperationException or ArgumentException or NotSupportedException)
            { return ("failed", error.Message); }
        }
    }

    internal static bool OutputAvailable(string path)
    {
        try { return Path.IsPathFullyQualified(path) && new FileInfo(path) is { Exists: true, Length: > 0 }; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static void Reveal(string path)
    {
        using var launched = Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"")
            { UseShellExecute = true });
    }

    internal static void Play(string path)
    {
        using var launched = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" });
    }
}
