using Prometheus.Core.Model;

namespace Prometheus.Core.Timeline;

public static class MediaPoolOperations
{
    public static bool AppearsInPool(Asset asset) => asset.TextOverlay == null &&
        !PlaceholderService.IsPlaceholder(asset) && !asset.Source.Uri.StartsWith("nested:", StringComparison.Ordinal);

    public static Asset? FindFile(Project project, string path, string? projectPath)
    {
        var fullPath = FilePath(path, projectPath);
        if (fullPath == null) return null;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return project.Assets.FirstOrDefault(asset => asset.Source.Kind is "local" or "mgt" &&
            string.Equals(FilePath(asset.Source.Uri, projectPath), fullPath, comparison));
    }

    private static string? FilePath(string path, string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile)
            path = uri.LocalPath;
        try
        {
            if (Path.IsPathFullyQualified(path)) return Path.GetFullPath(path);
            if (Path.IsPathRooted(path) || Uri.TryCreate(path, UriKind.Absolute, out _) || projectPath == null)
                return null;
            return Path.GetFullPath(path, Path.GetDirectoryName(Path.GetFullPath(projectPath))!);
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    private static string Name(string value)
    {
        var name = value.Trim();
        if (name.Length == 0 || name.Any(char.IsControl))
            throw new ArgumentException("El nombre no puede estar vacío ni contener caracteres de control.");
        return name;
    }

    public static void RenameAsset(Project project, string assetId, string name)
    {
        var asset = project.Assets.FirstOrDefault(a => a.Id == assetId)
            ?? throw new ArgumentException("Medio no encontrado.");
        asset.Name = Name(name);
    }

    public static MediaFolder CreateFolder(Project project, string name)
    {
        var folder = new MediaFolder { Name = FolderName(project, name) };
        project.MediaFolders.Add(folder);
        return folder;
    }

    public static void RenameFolder(Project project, string folderId, string name)
    {
        var folder = project.MediaFolders.FirstOrDefault(f => f.Id == folderId)
            ?? throw new ArgumentException("Carpeta no encontrada.");
        folder.Name = FolderName(project, name, folderId);
    }

    public static int DeleteFolder(Project project, string folderId)
    {
        if (project.MediaFolders.RemoveAll(folder => folder.Id == folderId) == 0)
            throw new ArgumentException("Carpeta no encontrada.");
        var assets = project.Assets.Where(asset => asset.FolderId == folderId).ToArray();
        foreach (var asset in assets) asset.FolderId = null;
        return assets.Length;
    }

    private static string FolderName(Project project, string name, string? except = null)
    {
        name = Name(name);
        if (project.MediaFolders.Any(f => f.Id != except && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Ya existe una carpeta con ese nombre.");
        return name;
    }

    public static void MoveAssets(Project project, IEnumerable<string> assetIds, string? folderId)
    {
        if (folderId != null && project.MediaFolders.All(f => f.Id != folderId))
            throw new ArgumentException("Carpeta de destino no encontrada.");
        var ids = assetIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) throw new ArgumentException("Selecciona al menos un medio.");
        var assets = ids.Select(id => project.Assets.FirstOrDefault(a => a.Id == id)
            ?? throw new ArgumentException("Medio no encontrado: " + id)).ToArray();
        foreach (var asset in assets) asset.FolderId = folderId;
    }
}
