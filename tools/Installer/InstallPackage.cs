using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Prometheus.Setup;

internal sealed record PackageFile(string Name, long Bytes, string Sha256, long ExpandedBytes,
    string? Url, string? Directory);
internal sealed record PackageData(string Version, string SourceCommit, PackageFile Editor,
    PackageFile Source, PackageFile[] Files);

internal static class InstallPackage
{
    internal static PackageData Data { get; } = ReadPackage();
    internal static string AppFolder => $"Prometheus-{Data.Version}";
    internal static string DefaultParent => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Prometheus");
    internal static string CacheFolder => $".prometheus-descargas-{Data.Version}";

    private static Stream Resource(string name) =>
        typeof(InstallPackage).Assembly.GetManifestResourceStream(name)
        ?? throw new InvalidDataException($"Falta {name} dentro del instalador.");

    private static PackageData ReadPackage()
    {
        using var input = Resource("Package.json");
        return JsonSerializer.Deserialize<PackageData>(input)
            ?? throw new InvalidDataException("La lista de archivos del instalador es inválida.");
    }

    internal static async Task<string> InstallAsync(string parent, string? localDelivery,
        IProgress<string>? status, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(parent))
            throw new IOException("Elige una carpeta de instalación.");
        parent = Path.GetFullPath(parent);
        var destination = Path.Combine(parent, AppFolder);
        if (Path.Exists(destination))
            throw new IOException($"Ya existe {destination}. Elige otra carpeta de instalación.");

        var cache = Path.Combine(parent, CacheFolder);
        var expanded = Data.Editor.ExpandedBytes + Data.Source.Bytes + Data.Files.Sum(file => file.ExpandedBytes);
        var downloads = localDelivery is null
            ? Data.Files.Where(file => !HasExpectedSize(Path.Combine(cache, file.Name), file)).Sum(file => file.Bytes)
            : 0;
        var drive = new DriveInfo(Path.GetPathRoot(parent)!);
        if (drive.AvailableFreeSpace < expanded + downloads + 100_000_000)
            throw new IOException("El disco no tiene espacio para el programa y sus descargas.");

        Directory.CreateDirectory(parent);
        var work = Path.Combine(parent, ".prometheus-setup-" + Guid.NewGuid().ToString("N"));
        var staging = Path.Combine(work, AppFolder);
        Directory.CreateDirectory(staging);
        FileStream? cacheLock = null;
        using var web = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            if (localDelivery is null)
            {
                Directory.CreateDirectory(cache);
                cacheLock = new FileStream(Path.Combine(cache, "descarga.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
            }

            status?.Report("Instalando el editor, MGT, MCP y las herramientas multimedia…");
            using (var editor = Resource(Data.Editor.Name))
            {
                await VerifyAsync(editor, Data.Editor, token);
                await ExtractAsync(editor, Data.Editor, staging, token);
            }

            foreach (var file in Data.Files)
            {
                token.ThrowIfCancellationRequested();
                var path = localDelivery is null
                    ? await GetDownloadAsync(web, cache, file, status, token)
                    : Path.Combine(localDelivery, file.Directory!, file.Name);
                status?.Report($"Instalando {Label(file)}…");
                await using var input = OpenPayload(path);
                await VerifyAsync(input, file, token);
                if (file.Name.EndsWith(".tar.gz", StringComparison.Ordinal))
                    await ExtractAsync(input, file, staging, token);
                else
                    await CopyAsync(input, Path.Combine(staging, file.Name), token);
            }

            var sourceFolder = Path.Combine(staging, "CodigoFuente");
            Directory.CreateDirectory(sourceFolder);
            using (var source = Resource(Data.Source.Name))
            {
                await VerifyAsync(source, Data.Source, token);
                await CopyAsync(source, Path.Combine(sourceFolder, Data.Source.Name), token);
            }
            File.WriteAllText(Path.Combine(sourceFolder, "COMMIT.txt"), Data.SourceCommit + Environment.NewLine);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
            if (localDelivery is null)
            {
                foreach (var file in Data.Files)
                    TryDelete(Path.Combine(cache, file.Name));
            }
            return destination;
        }
        finally
        {
            cacheLock?.Dispose();
            if (Path.GetDirectoryName(work) == Path.TrimEndingDirectorySeparator(parent) &&
                Path.GetFileName(work).StartsWith(".prometheus-setup-", StringComparison.Ordinal))
            {
                try { Directory.Delete(work, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool HasExpectedSize(string path, PackageFile file)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length == file.Bytes;
    }

    private static FileStream OpenPayload(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task VerifyAsync(Stream input, PackageFile file, CancellationToken token)
    {
        if (input.Length != file.Bytes ||
            !Convert.ToHexString(await SHA256.HashDataAsync(input, token))
                .Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"El SHA-256 de {Label(file)} no coincide con esta versión.");
        input.Position = 0;
    }

    private static async Task ExtractAsync(Stream input, PackageFile file, string staging, CancellationToken token)
    {
        using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        using var archive = new TarReader(gzip, leaveOpen: false);
        long total = 0;
        while (await archive.GetNextEntryAsync(copyData: false, cancellationToken: token) is { } entry)
        {
            token.ThrowIfCancellationRequested();
            if (entry.EntryType != TarEntryType.RegularFile)
                throw new InvalidDataException($"{file.Name} incluye una entrada que no es un archivo.");
            total = checked(total + entry.Length);
            if (total > file.ExpandedBytes)
                throw new InvalidDataException($"El contenido de {file.Name} excede el tamaño de la versión.");
            var components = entry.Name.Split('/');
            if (components.Any(part => part is "" or "." or ".." ||
                part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidDataException($"{file.Name} contiene un nombre de archivo no válido.");
            var path = Path.Combine(staging, Path.Combine(components));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await CopyAsync(entry.DataStream ?? Stream.Null, path, token);
        }
        if (total != file.ExpandedBytes)
            throw new InvalidDataException($"El contenido de {file.Name} quedó incompleto.");
    }

    private static async Task CopyAsync(Stream input, string path, CancellationToken token)
    {
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous);
        await input.CopyToAsync(output, token);
    }

    private static async Task<string> GetDownloadAsync(HttpClient web, string cache, PackageFile file,
        IProgress<string>? status, CancellationToken token)
    {
        var path = Path.Combine(cache, file.Name);
        if (HasExpectedSize(path, file))
        {
            try
            {
                await using var cached = OpenPayload(path);
                await VerifyAsync(cached, file, token);
                return path;
            }
            catch (InvalidDataException) { }
        }

        var temp = path + ".part";
        TryDelete(path);
        TryDelete(temp);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await DownloadAsync(web, file, temp, status, token);
                    await using (var saved = OpenPayload(temp))
                        await VerifyAsync(saved, file, token);
                    File.Move(temp, path);
                    return path;
                }
                catch (HttpRequestException error) when (attempt < 2 &&
                    (error.StatusCode == null || error.StatusCode == HttpStatusCode.RequestTimeout ||
                     (int)error.StatusCode >= 500))
                {
                    TryDelete(temp);
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                }
            }
        }
        finally { TryDelete(temp); }
    }

    private static async Task DownloadAsync(HttpClient web, PackageFile file, string path,
        IProgress<string>? status, CancellationToken token)
    {
        if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.Host != "github.com")
            throw new InvalidDataException("El origen del componente no es un repositorio de GitHub.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        status?.Report($"Descargando {Label(file)} desde GitHub…");
        try
        {
            using var response = await web.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new FileNotFoundException($"GitHub todavía no ofrece {Label(file)}. Comprueba la publicación e inténtalo de nuevo.");
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long size && size != file.Bytes)
                throw new InvalidDataException($"GitHub devolvió un tamaño inesperado para {Label(file)}.");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1024 * 1024, FileOptions.Asynchronous);
            var buffer = new byte[1024 * 1024];
            long bytes = 0;
            long lastReport = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, timeout.Token)) != 0)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(120));
                bytes += read;
                if (bytes > file.Bytes)
                    throw new InvalidDataException($"El tamaño de {Label(file)} excede el esperado.");
                await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                if (bytes - lastReport >= 16 * 1024 * 1024)
                {
                    status?.Report($"Descargando {Label(file)}… {bytes * 100 / file.Bytes}%");
                    lastReport = bytes;
                }
            }
            if (bytes != file.Bytes)
                throw new EndOfStreamException($"La descarga de {Label(file)} quedó incompleta.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new HttpRequestException($"GitHub dejó de responder al descargar {Label(file)}.",
                inner: null, statusCode: HttpStatusCode.RequestTimeout);
        }
    }

    private static string Label(PackageFile file) =>
        file.Name.Replace($"Prometheus-{Data.Version}-", "").Replace(".tar.gz", "");

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
