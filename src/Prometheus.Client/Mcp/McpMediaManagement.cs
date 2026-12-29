using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Mcp;

internal sealed class McpMediaManagement(ProjectController controller)
{
    private readonly Dictionary<string, RelinkPlan> _plans = new();
    private sealed record RelinkPlan(long Version, string? Path, FolderMediaRelink.Item[] Items, DateTime Expires);

    internal static object WebState(Asset asset, string projectId)
    {
        var state = WebMediaService.GetState(asset.Id);
        var released = ManagedWebDownload.IsReleased(projectId, asset, asset.EffectiveLocator?.Path);
        var stage = released && state?.Stage is (null or "ready") ? "released" : state?.Stage;
        return new { asset_id = asset.Id, name = asset.Name, url = asset.Source.Uri,
            preferred_quality = asset.WebPreferredQuality, pending = WebMediaService.IsPending(asset),
            downloading = WebMediaService.IsDownloading(asset.Id),
            active_path = asset.EffectiveLocator?.Path, released, stage,
            message = stage == "released" ? "Descarga liberada; disponible para recuperar." : state?.Message,
            percent = state?.Percent,
            representations = asset.Representations.Select(rep => new
            {
                role = rep.Role, path = rep.Locator.Path, exists = File.Exists(rep.Locator.Path),
                format = Path.GetExtension(rep.Locator.Path), size_bytes = rep.SizeBytes,
                released = ManagedWebDownload.IsReleased(projectId, asset, rep.Locator.Path)
            }).ToArray() };
    }

    private static WebDownloadQuality? ReadWebQuality(JsonElement args) => McpJson.String(args, "quality") switch
    {
        null => null,
        "light" => WebDownloadQuality.Light,
        "complete" => WebDownloadQuality.Complete,
        _ => throw new ArgumentException("quality debe ser light o complete.")
    };

    internal async Task<object> WebAsync(JsonElement args)
    {
        var op = McpJson.String(args, "operation") ?? "status";
        if (op == "request")
        {
            var url = McpJson.String(args, "url") ?? throw new ArgumentException("Indica url.");
            if (!WebMediaService.TryUrl(url, out var source)) throw new ArgumentException("Enlace HTTP/HTTPS inválido.");
            var projectId = controller.CurrentProject.Id;
            var asset = await WebMediaService.ImportAsync(controller, source.ToString(), quality: ReadWebQuality(args),
                waitForDownload: false, offerCanvas: false);
            if (asset == null || controller.CurrentProject.Id != projectId)
                throw new InvalidOperationException("No se pudo registrar la descarga en el proyecto actual.");
            return WebState(asset, projectId);
        }
        var id = McpJson.String(args, "asset_id");
        var assets = controller.CurrentProject.Assets.Where(asset => asset.Source.Kind == "web").ToArray();
        if (op == "status" && id == null) return new { assets = assets.Select(asset => WebState(asset, controller.CurrentProject.Id)).ToArray() };
        var target = assets.SingleOrDefault(asset => asset.Id == id) ??
            throw new ArgumentException("Referencia web no encontrada. Indica asset_id.");
        switch (op)
        {
            case "status": break;
            case "cancel":
                if (WebMediaService.IsDownloading(target.Id)) WebMediaService.Cancel(target.Id);
                break;
            case "retry":
            case "resolve":
                _ = WebMediaService.ResolveAsync(controller, target.Id,
                    redownload: op == "retry", quality: ReadWebQuality(args), offerCanvas: false);
                break;
            default: throw new ArgumentException("Operación web desconocida: " + op);
        }
        return WebState(controller.CurrentProject.Assets.Single(asset => asset.Id == target.Id), controller.CurrentProject.Id);
    }

    internal async Task<object> RelinkAsync(JsonElement args, CancellationToken token)
    {
        var op = McpJson.String(args, "operation") ?? "missing";
        var path = controller.ResourceProjectPath;
        var version = controller.StateVersion;
        var project = controller.CurrentProject;
        if (op == "apply")
        {
            var id = McpJson.String(args, "plan_id") ?? "";
            if (!_plans.Remove(id, out var plan) || plan.Expires < DateTime.UtcNow ||
                plan.Version != version || plan.Path != path)
                throw new InvalidOperationException("El proyecto o el plan cambió. Vuelve a revisar las coincidencias.");
            var ready = plan.Items.Where(item => item.File != null).ToArray();
            if (args.TryGetProperty("asset_ids", out _))
            {
                var ids = ReadIds(args, "asset_ids");
                if (!ids.All(id => ready.Any(item => item.Asset.Id == id)))
                    throw new ArgumentException("La selección contiene medios sin coincidencia validada.");
                ready = ready.Where(item => ids.Contains(item.Asset.Id)).ToArray();
            }
            var count = 0;
            if (ready.Length > 0)
            {
                controller.Transport.Pause();
                controller.UndoRedo.Commit(candidate => count = FolderMediaRelink.Apply(candidate, path, ready),
                    "Reconectar medios");
            }
            return new { relinked = count, items = ready.Select(DescribeRelink).ToArray(),
                revision = controller.CurrentProject.Revision };
        }
        var items = FolderMediaRelink.Missing(project, path);
        if (op == "missing") return new { items = items.Select(DescribeRelink).ToArray() };
        if (op != "evaluate") throw new ArgumentException("Operación de revinculación desconocida: " + op);
        var folder = McpJson.String(args, "folder");
        if (McpJson.String(args, "asset_id") is { } assetId)
        {
            var asset = project.Assets.SingleOrDefault(asset => asset.Id == assetId)
                ?? throw new ArgumentException("Medio no encontrado.");
            var source = McpJson.String(args, "file_path") ?? throw new ArgumentException("Falta file_path.");
            var old = ProjectMediaRecovery.RecordedPath(asset, path);
            var picked = await FolderMediaRelink.PickAsync(project, new(asset, old), source, token);
            var pending = items.Where(item => item.Asset.Id != asset.Id).ToArray();
            items = McpJson.Bool(args, "include_neighbors") && old != null
                ? await FolderMediaRelink.SearchAsync(project, [picked, .. pending], FolderMediaRelink.FromAnchor(old, source), token)
                : [picked];
        }
        else if (folder != null)
        {
            items = await FolderMediaRelink.SearchAsync(project, items, FolderMediaRelink.ForFolder(items, folder), token);
        }
        else throw new ArgumentException("Indica folder o asset_id con file_path.");
        if (controller.StateVersion != version || controller.ResourceProjectPath != path)
            throw new InvalidOperationException("El proyecto cambió durante la revisión.");
        foreach (var key in _plans.Where(entry => entry.Value.Expires < DateTime.UtcNow).Select(entry => entry.Key).ToArray())
            _plans.Remove(key);
        if (_plans.Count >= 16) _plans.Remove(_plans.Keys.First());
        var planId = Guid.NewGuid().ToString("N");
        _plans.Add(planId, new(version, path, items, DateTime.UtcNow.AddMinutes(15)));
        return new { plan_id = planId, items = items.Select(DescribeRelink).ToArray() };
    }

    private static object DescribeRelink(FolderMediaRelink.Item item) =>
        new { asset_id = item.Asset.Id, name = item.Asset.Name, old_path = item.OldPath,
            file_path = item.File?.Path, problem = item.Problem, candidates = item.Candidates };

    internal async Task<object> LinksAsync(JsonElement args)
    {
        var op = McpJson.String(args, "operation") ?? throw new ArgumentException("Falta operation.");
        if (op == "add") return new { added = LinkShelfService.AddText(controller, McpJson.String(args, "text")) };
        var ids = ReadIds(args, "link_ids");
        var projectId = controller.CurrentProject.Id;
        var ordered = controller.CurrentProject.LinkShelf.Where(item => ids.Contains(item.Id)).Select(item => item.Id).ToArray();
        if (ordered.Length != ids.Length) throw new ArgumentException("Hay una referencia que no existe en la bandeja.");
        switch (op)
        {
            case "restore": LinkShelfService.Restore(controller, ids); break;
            case "remove":
                controller.UndoRedo.Commit(project => project.LinkShelf.RemoveAll(item => ids.Contains(item.Id)), "Quitar referencias");
                break;
            case "move":
                if (ids.Length != 1) throw new ArgumentException("Selecciona una referencia para reordenar.");
                var index = McpJson.Int(args, "index", -1);
                if (index < 0 || index >= controller.CurrentProject.LinkShelf.Count)
                    throw new ArgumentException("Posición de referencia fuera de la bandeja.");
                controller.UndoRedo.Commit(project =>
                {
                    var item = project.LinkShelf.Single(item => item.Id == ids[0]);
                    project.LinkShelf.Remove(item);
                    project.LinkShelf.Insert(index, item);
                }, "Reordenar bandeja");
                break;
            case "refresh":
                foreach (var id in ordered) _ = WebShelfMetadataService.ProbeAsync(controller, id);
                break;
            case "promote":
                var promoted = new List<object>();
                foreach (var id in ordered)
                {
                    if (controller.CurrentProject.Id != projectId) break;
                    var asset = await LinkShelfService.PromoteAsync(controller, id, waitForDownload: false);
                    promoted.Add(new { link_id = id, asset_id = asset?.Id });
                }
                return new { promoted };
            case "insert":
                var at = McpJson.Number(args, "at_seconds");
                if (!double.IsFinite(at) || at < 0) throw new ArgumentException("El tiempo debe ser finito y positivo.");
                if (ids.Length > 1) return new { placed = await LinkShelfService.InsertBatchAtAsync(controller, ids, at, waitForDownload: false) };
                var result = await LinkShelfService.InsertAtAsync(controller, ids[0], at, waitForDownload: false);
                return new { placed = result == null ? 0 : 1, asset_id = result?.Id };
            default: throw new ArgumentException("Operación de bandeja desconocida: " + op);
        }
        return new { operation = op, link_ids = ordered, revision = controller.CurrentProject.Revision };
    }

    internal static string[] ReadIds(JsonElement args, string name)
    {
        var ids = McpJson.Array(args, name).EnumerateArray().Select(item =>
            item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())
                ? item.GetString()! : throw new ArgumentException(name + " debe contener identificadores."))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) throw new ArgumentException("Falta al menos un identificador en " + name);
        return ids;
    }
}
