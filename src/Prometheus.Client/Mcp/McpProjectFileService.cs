using System;
using System.Linq;
using System.IO;
using Prometheus.Core.Storage;
using Prometheus.Core.Preflight;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Client.Services;

namespace Prometheus.Client.Mcp;

internal static class McpProjectFileService
{
    internal static bool IsReadOnly(string? operation) => operation is "recent" or "recoveries" or
        "recovery_status" or "offline_status";

    internal static object StartupState(ProjectController controller) => new
    {
        startup_pending = controller.StartupPending, recovery_open = controller.RecoveryOpen,
        offline_request_id = controller.OfflineRequestId
    };

    private static object Recovery(ProjectRecoveryEntry entry) => new
    {
        file_path = entry.FilePath, original_path = entry.OriginalPath, name = entry.Name,
        saved_utc = entry.SavedUtc, revision = entry.Revision, is_backup = entry.IsBackup
    };

    public static async Task<object> ExecuteAsync(ProjectController controller, JsonElement args, CancellationToken cancellation = default)
    {
        var operation = McpJson.String(args, "operation")
            ?? throw new ArgumentException("Falta operation");
        var path = McpJson.String(args, "file_path");
        var discard = McpJson.Bool(args, "discard_unsaved");
        var recovered = 0;
        IReadOnlyList<MissingAssetInfo> missing = [];
        switch (operation)
        {
            case "new":
                controller.NewProjectWithoutDialog(McpJson.String(args, "name"), discard);
                break;
            case "close":
                controller.CloseProjectWithoutDialog(discard);
                break;
            case "open":
                if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Falta file_path");
                (recovered, missing) = await controller.OpenProjectWithoutDialogAsync(path, discard, cancellation);
                break;
            case "recent":
                var recent = controller.RecentProjects.ToArray();
                return new { projects = await Task.Run(() => recent.Select(file => new
                    { file_path = file, name = Path.GetFileNameWithoutExtension(file), exists = File.Exists(file) }).ToArray(), cancellation) };
            case "clear_recent":
                controller.ClearRecentProjects();
                return new { cleared = true };
            case "recovery_status":
                return new { open = controller.RecoveryOpen, request_id = controller.RecoveryRequestId, startup_pending = controller.StartupPending,
                    recoveries = controller.OfferedRecoveries.Select(Recovery).ToArray() };
            case "dismiss_recovery":
                return new { dismissed = controller.DismissRecovery(McpJson.String(args, "request_id")) };
            case "offline_status":
                return new { request_id = controller.OfflineRequestId,
                    missing_assets = controller.OfflineDialog?.Items.Select(item => new
                    {
                        asset_id = item.AssetId, name = item.AssetName, expected_path = item.ExpectedPath,
                        kind = item.Kind, resolved_path = item.ResolvedPath, status = item.StatusText
                    }).ToArray() ?? [] };
            case "continue_offline":
            case "cancel_offline":
                var request = McpJson.String(args, "request_id") ?? throw new ArgumentException("Falta request_id");
                controller.AnswerOffline(request, operation == "continue_offline");
                return new { request_id = request, accepted = true, operation };
            case "recoveries":
                return new { recoveries = (await Task.Run(() => controller.RecoveryCandidates(path), cancellation))
                    .Select(Recovery).ToArray() };
            case "recover":
                if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Falta file_path");
                await controller.RecoverProjectWithoutDialogAsync(path, discard, cancellation);
                break;
            case "save":
                path ??= controller.CurrentProjectPath;
                if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Falta file_path para el primer guardado");
                controller.SaveProjectToPath(path);
                break;
            default: throw new ArgumentException("Operación project_file desconocida: " + operation);
        }
        var project = controller.CurrentProject;
        return new { operation, project_id = project.Id, project_name = project.Name,
            revision = project.Revision, file_path = controller.CurrentProjectPath,
            dirty = controller.IsDirty, recovered_assets = recovered, missing_assets = missing.Count,
            offline_assets = missing.Select(item => new { asset_id = item.AssetId, name = item.AssetName,
                expected_path = item.ExpectedPath, kind = item.Kind }).ToArray() };
    }
}
