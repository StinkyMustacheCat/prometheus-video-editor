using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;

internal static class Program
{
private static readonly string Version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
    ?.InformationalVersion.Split('+')[0] ?? typeof(Program).Assembly.GetName().Version!.ToString(3);
// stdout belongs exclusively to the MCP JSON-RPC transport.
public static async Task Main()
{
    var session = Guid.NewGuid().ToString("N");
    string? clientName = null;
    using var stopped = new CancellationTokenSource();
    Task? monitor = null;
    var logLevel = 4;
    while (await Console.In.ReadLineAsync() is { } line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var method = root.TryGetProperty("method", out var m) ? m.GetString() : "";
            if (method == "initialize") clientName = ReadClientName(root);
            if (method == "notifications/initialized" && clientName != null && monitor == null)
            {
                _ = NotifyConnectedAsync(session, clientName);
                monitor = ReportExportFailuresAsync(() => Volatile.Read(ref logLevel) <= 4, stopped.Token);
            }
            if (!root.TryGetProperty("id", out var id)) continue;
            object response = method switch
            {
                "initialize" => Result(id, new
                {
                    protocolVersion = root.TryGetProperty("params", out var init) &&
                        init.TryGetProperty("protocolVersion", out var requested) &&
                        requested.GetString() is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25"
                            ? requested.GetString()! : "2025-11-25",
                    capabilities = new { tools = new { listChanged = false }, logging = new { } },
                    instructions = "Para crear o adaptar una animación MGT, llama una vez a mgt_guide con los temas del encargo y su destino. El destino predeterminado es el motor en vivo de Prometheus. Para abrir o entregar XML y PRPROJ usa premiere_interchange.",
                    serverInfo = new { name = "prometheus-v3-2", version = Version }
                }),
                "ping" => Result(id, new { }),
                "logging/setLevel" => SetLogLevel(id, root, ref logLevel),
                "tools/list" => Result(id, new { tools = Tools.Select(t => new
                    { name = t.name, description = t.description, inputSchema = t.inputSchema }).ToArray() }),
                "tools/call" => await CallAsync(id, root, session, clientName),
                _ => Error(id, -32601, "Método no disponible: " + method)
            };
            await WriteMessageAsync(response);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("MCP: " + ex.Message);
            await WriteMessageAsync(Error(null, -32700, "JSON-RPC inválido"));
        }
    }
    stopped.Cancel();
    if (monitor != null) await monitor;
}

private static readonly SemaphoreSlim Output = new(1);

static async Task WriteMessageAsync(object message, CancellationToken cancellation = default)
{
    await Output.WaitAsync(cancellation);
    try
    {
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), cancellation);
        await Console.Out.FlushAsync(cancellation);
    }
    finally { Output.Release(); }
}

static object SetLogLevel(JsonElement id, JsonElement root, ref int current)
{
    string[] levels = ["debug", "info", "notice", "warning", "error", "critical", "alert", "emergency"];
    if (!root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object ||
        !parameters.TryGetProperty("level", out var value) || value.ValueKind != JsonValueKind.String ||
        Array.IndexOf(levels, value.GetString()) < 0)
        return Error(id, -32602, "Nivel de registro no válido");
    Volatile.Write(ref current, Array.IndexOf(levels, value.GetString()));
    return Result(id, new { });
}

static async Task ReportExportFailuresAsync(Func<bool> enabled, CancellationToken cancellation)
{
    var sent = new HashSet<string>(StringComparer.Ordinal);
    while (!cancellation.IsCancellationRequested)
    {
        try
        {
            if (enabled())
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(1.5));
                using var pipe = new NamedPipeClientStream(".", PipeName() + "-ExportFailures", PipeDirection.In,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(timeout.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                if (await reader.ReadLineAsync(timeout.Token) is { } line)
                {
                    using var notices = JsonDocument.Parse(line);
                    foreach (var notice in notices.RootElement.EnumerateArray())
                    {
                        if (notice.GetProperty("event_id").GetString() is not { } key || sent.Contains(key)) continue;
                        var logger = notice.TryGetProperty("kind", out var kind) && kind.GetString() == "premiere"
                            ? "prometheus.premiere" : "prometheus.export_queue";
                        await WriteMessageAsync(new { jsonrpc = "2.0", method = "notifications/message",
                            @params = new { level = "error", logger, data = notice } }, cancellation);
                        sent.Add(key);
                        break;
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or JsonException) { }
        try { await Task.Delay(TimeSpan.FromSeconds(2), cancellation); }
        catch (OperationCanceledException) { break; }
    }
}

static string ReadClientName(JsonElement request)
{
    if (!request.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object ||
        !parameters.TryGetProperty("clientInfo", out var info) || info.ValueKind != JsonValueKind.Object)
        return "Cliente MCP";
    foreach (var key in new[] { "title", "name" })
        if (info.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(value.GetString()))
            return value.GetString()!.Trim();
    return "Cliente MCP";
}

static string PipeName() => Environment.GetEnvironmentVariable("PROMETHEUS_MCP_PIPE_NAME")
    ?? "PrometheusV32-Mcp-" + Environment.UserName;

static NamedPipeClientStream ConnectPipe() => new(".", PipeName(),
    PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

static async Task NotifyConnectedAsync(string session, string clientName)
{
    try
    {
        using var pipe = ConnectPipe();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await pipe.ConnectAsync(timeout.Token);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(new { tool = "client_connected", session, clientName }));
        await reader.ReadLineAsync(timeout.Token);
    }
    catch (Exception error) when (error is IOException or OperationCanceledException)
    {
        // Tool calls also announce the session if the editor was unavailable at initialization.
    }
}

static async Task<object> CallAsync(JsonElement id, JsonElement root, string session, string? clientName)
{
    if (!root.TryGetProperty("params", out var parameters) ||
        !parameters.TryGetProperty("name", out var nameElement))
        return Error(id, -32602, "Falta el nombre de la herramienta");
    var name = nameElement.GetString() ?? "";
    if (!Tools.Any(t => t.name == name)) return Error(id, -32602, "Herramienta desconocida: " + name);
    var arguments = parameters.TryGetProperty("arguments", out var a) ? a : JsonSerializer.SerializeToElement(new { });
    if (name == MgtAuthoringGuide.ToolName)
    {
        try { return GuideResult(MgtAuthoringGuide.Read(arguments), false); }
        catch (ArgumentException error) { return GuideResult(error.Message, true); }
        catch (InvalidOperationException error) { return GuideResult(error.Message, true); }
    }
    try
    {
        using var pipe = ConnectPipe();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await pipe.ConnectAsync(2000, timeout.Token);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(new { tool = name, arguments, session, clientName }));
        var reply = await reader.ReadLineAsync(timeout.Token)
            ?? throw new IOException("El editor cerró la conexión MCP");
        using var parsed = JsonDocument.Parse(reply);
        var value = parsed.RootElement.Clone();
        var failed = value.ValueKind == JsonValueKind.Object &&
            value.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) &&
            !value.TryGetProperty("state", out _);
        return Result(id, new { content = new[] { new { type = "text", text = value.GetRawText() } },
            isError = failed });
    }
    catch (Exception ex)
    {
        return Result(id, new { content = new[] { new { type = "text",
            text = "No se pudo comunicar con Prometheus. Canal: " + PipeName() +
                ". Puente: " + Environment.ProcessPath + ". " +
                (ex is OperationCanceledException or TimeoutException
                    ? "Se agotó el tiempo de conexión o respuesta. Abre el editor y vuelve a configurar MCP desde su carpeta actual."
                    : ex.Message) } }, isError = true });
    }

    object GuideResult(string text, bool isError) => Result(id, new { content = new[] { new { type = "text", text } }, isError });
}

static object Result(JsonElement? id, object result) => new { jsonrpc = "2.0", id, result };
static object Error(JsonElement? id, int code, string message) => new
    { jsonrpc = "2.0", id, error = new { code, message } };

static readonly (string name, string description, object inputSchema)[] Tools =
[
    ("get_state", "Consulta el estado compacto del proyecto abierto en Prometheus Avalonia.",
        Schema(new { scope = new { type = "string", @enum = new[] { "summary", "project", "media_pool", "sequence", "selection", "io", "tracks", "gaps", "links", "transcriptions", "processing", "playback", "memory" }, description = "memory requiere PROMETHEUS_O3_MEMORY_TRACE=1." },
            track_ids = new { type = "array", items = new { type = "string" } },
            track_id = new { type = "string", description = "Filtro opcional de pista para gaps." },
            folder_id = new { type = new[] { "string", "null" }, description = "En media_pool: omitir para todos, null para Sin carpeta, o ID de carpeta." },
            document_id = new { type = "string" }, offset = new { type = "integer" }, limit = new { type = "integer" } })),
    ("inspect_clip", "Inspecciona un clip y su contenido anidado, si existe.",
        Schema(new { clip_id = new { type = "string" }, compact = new { type = "boolean" } })),
    ("get_catalog", "Consulta las acciones disponibles en esta versión del editor.",
        Schema(new { kind = new { type = "string" }, filter = new { type = "string" } })),
    (MgtAuthoringGuide.ToolName, "Guía de creación de animaciones MGT. Antes de generar un título animado, una imagen en movimiento, subtítulos o una transición, pide en una sola llamada los temas relevantes. Incluye un contrato compatible con el destino y funciona con el editor cerrado.",
        Schema(new { topics = new { type = "array", minItems = 1, maxItems = MgtAuthoringGuide.TopicNames.Length,
                description = "Temas del encargo. Combina text e images para animar una foto con un título.",
                items = new { type = "string", @enum = MgtAuthoringGuide.TopicNames } },
            target = new { type = "string", @enum = MgtAuthoringGuide.Targets, @default = "prometheus_live" } }, ["topics"])),
    ("evaluate_changelist", "Valida un lote sin modificar el proyecto y devuelve un plan.",
        Schema(new { actions = new { type = "array", items = new { type = "object" } }, expected_revision = new { type = "integer" } }, ["actions"])),
    ("apply_changelist", "Confirma un plan evaluado en un único paso de Undo.",
        Schema(new { plan_id = new { type = "string" }, actions = new { type = "array", items = new { type = "object" } },
            expected_revision = new { type = "integer" }, mode = new { type = "string" } })),
    ("editor_action", "Controla transporte, lector y selección sin crear un paso de Undo.",
        Schema(new { id = new { type = "string" }, seconds = new { type = "number" },
            frames = new { type = "integer" }, clip_id = new { type = "string" },
            clip_ids = new { type = "array", items = new { type = "string" } }, enabled = new { type = "boolean" },
            speed = new { type = "number" }, quality_index = new { type = "integer" }, refresh_index = new { type = "integer" } }, ["id"])),
    ("editor_history", "Consulta historial o avisos del editor, deshace o rehace cambios.",
        Schema(new { operation = new { type = "string", @enum = new[] { "list", "notifications", "undo", "redo" } },
            offset = new { type = "integer" }, limit = new { type = "integer" } }, ["operation"])),
    ("capture_frame", "Captura el fotograma compuesto como PNG, JPEG o medio editable.",
        Schema(new { mode = new { type = "string", @enum = new[] { "save_png", "save_jpeg", "add_to_media", "insert", "overlay" } },
            at_seconds = new { type = "number" }, output_path = new { type = "string" },
            background = new { type = "string" }, overwrite = new { type = "boolean" } })),
    ("project_file", "Gestiona proyectos, proyectos recientes y avisos de recuperación o medios sin conexión.",
        Schema(new { operation = new { type = "string", @enum = new[] { "new", "open", "close", "save", "recent", "clear_recent", "recoveries", "recover", "recovery_status", "dismiss_recovery", "offline_status", "continue_offline", "cancel_offline" } },
            file_path = new { type = "string" }, name = new { type = "string" },
            request_id = new { type = "string" }, discard_unsaved = new { type = "boolean" } }, ["operation"])),
    ("media_relink", "Lista medios sin conexión, revisa reemplazos o una carpeta y aplica un plan validado.",
        Schema(new { operation = new { type = "string", @enum = new[] { "missing", "evaluate", "apply" } },
            folder = new { type = "string" }, asset_id = new { type = "string" }, file_path = new { type = "string" },
            include_neighbors = new { type = "boolean" }, plan_id = new { type = "string" },
            asset_ids = new { type = "array", items = new { type = "string" } } }, ["operation"])),
    ("link_shelf", "Gestiona referencias de la bandeja y las envía por ID a Medios o al montaje.",
        Schema(new { operation = new { type = "string", @enum = new[] { "add", "remove", "restore", "move", "refresh", "promote", "insert" } },
            text = new { type = "string" }, link_ids = new { type = "array", items = new { type = "string" } },
            index = new { type = "integer" }, at_seconds = new { type = "number" } }, ["operation"])),
    ("editor_runtime", "Consulta y ajusta prerender y procesamiento, exporta diagnósticos o revisa y limpia caché regenerable.",
        Schema(new { operation = new { type = "string", @enum = new[] { "prerender_status", "prerender_start", "prerender_stop",
                "prerender_settings", "storage_inventory", "storage_clean", "web_storage_review", "web_storage_release",
                "web_storage_restore", "web_storage_verify", "web_storage_status", "web_storage_cancel", "processing_status", "processing_settings",
                "processing_test", "processing_diagnostics", "transcript_export" } },
            heavy_only = new { type = "boolean" }, clip_ids = new { type = "array", items = new { type = "string" } },
            scope = new { type = "string", @enum = new[] { "editor", "all", "marked", "selection" } },
            job_id = new { type = "string" },
            enabled = new { type = "boolean" }, automatic = new { type = "boolean" }, paused_for_storage = new { type = "boolean" },
            short_edge = new { type = "integer" }, video_mbps = new { type = "integer" }, disk_mib = new { type = "integer" },
            idle_seconds = new { type = "integer" }, format = new { type = "string" }, encoder = new { type = "string" },
            plan_id = new { type = "string" }, categories = new { type = "array", items = new { type = "string" } },
            entry_ids = new { type = "array", items = new { type = "string" }, description = "Archivos revisados, para liberar o recuperar." },
            pause_after = new { type = "boolean" }, offset = new { type = "integer" }, limit = new { type = "integer" },
            function = new { type = "string" }, backend = new { type = "string" }, adapter_key = new { type = "string" },
            cpu_threads = new { type = "integer" }, output_path = new { type = "string" },
            document_id = new { type = "string" }, sequence_id = new { type = "string" } }, ["operation"])),
    ("web_media", "Consulta archivos, progreso y variantes o inicia, reintenta y cancela descargas por medio.",
        Schema(new { operation = new { type = "string", @enum = new[] { "status", "resolve", "retry", "cancel" } },
            asset_id = new { type = "string" }, force = new { type = "boolean" },
            quality = new { type = "string", @enum = new[] { "light", "complete" } } }, ["operation"])),
    ("media_analysis", "Inicia, consulta o cancela trabajos de Whisper, SAM, silencios o proxy alfa de previsualización.",
        Schema(new { operation = new { type = "string", @enum = new[] { "start", "list", "status", "cancel" } },
            kind = new { type = "string", @enum = new[] { "whisper", "sam_seed", "sam_track", "silence", "alpha_proxy" } },
            job_id = new { type = "string" }, clip_id = new { type = "string" }, asset_id = new { type = "string" }, sequence_id = new { type = "string" },
            expected_revision = new { type = "integer" }, at_seconds = new { type = "number" }, mask_id = new { type = "string" },
            repair = new { type = "boolean" }, name = new { type = "string" }, caption_mode = new { type = "string", @enum = new[] { "phrase", "word" } },
            apply_captions = new { type = "boolean" }, apply = new { type = "boolean" }, ripple = new { type = "boolean" },
            preset = new { type = "string", @enum = new[] { "soft", "balanced", "aggressive" } },
            points = new { type = "array", items = Schema(new { x = new { type = "number", minimum = 0, maximum = 1 },
                y = new { type = "number", minimum = 0, maximum = 1 }, positive = new { type = "boolean" } }, ["x", "y"]) }
        }, ["operation"])),
    ("premiere_interchange", "Inspecciona o importa XML y PRPROJ de Premiere. Exporta montajes del proyecto activo en segundo plano y devuelve un job_id para status o cancel. Los fallos se notifican automáticamente.",
        Schema(new { operation = new { type = "string", @enum = new[] { "inspect", "import", "export", "status", "cancel" } },
            file_path = new { type = "string", description = "Ruta absoluta a XML o PRPROJ para inspect o import." },
            sequence_indexes = new { type = "array", minItems = 1, items = new { type = "integer", minimum = 0 },
                description = "Índices de inspect. Al omitirlos, se seleccionan las secuencias principales recomendadas." },
            discard_unsaved = new { type = "boolean", description = "Permite que import reemplace el proyecto activo con cambios sin guardar." },
            output_path = new { type = "string", description = "Ruta absoluta a .xml o .prproj para export." },
            sequence_ids = new { type = "array", minItems = 1, items = new { type = "string" },
                description = "IDs devueltos por get_state (scope project). Predeterminado: montaje activo." },
            expected_project_id = new { type = "string" }, expected_revision = new { type = "integer" },
            transitions = new { type = "string", @enum = new[] { "keep_and_render", "keep", "cuts", "render" }, @default = "keep_and_render" },
            nested = new { type = "string", @enum = new[] { "editable", "render" }, @default = "editable" },
            render_mgt = new { type = "boolean", @default = true },
            subtitles = new { type = "boolean", description = "Guarda un SRT por montaje en la entrega XML." },
            collect_media = new { type = "boolean" }, overwrite = new { type = "boolean" },
            job_id = new { type = "string" } }, ["operation"])),
    ("export_sequence", "Prepara trabajos sin ejecutarlos, inicia la cola persistente y consulta fallos de exportación MP4, MOV o WAV.",
        Schema(new { operation = new { type = "string", @enum = new[] { "preflight", "preview", "prepare", "run_queue", "list", "reveal_output", "play_output", "review_cleanup",
                "start", "resume", "status", "retry", "cancel", "remove", "failures", "ack_failure" } },
            output_path = new { type = "string" }, job_id = new { type = "string" },
            event_id = new { type = "string" }, offset = new { type = "integer", minimum = 0 },
            limit = new { type = "integer", minimum = 1, maximum = 100 },
            expected_revision = new { type = "integer" }, overwrite = new { type = "boolean" },
            format = new { type = "string", @enum = new[] { "mp4", "hevc", "prores422", "prores4444", "wav" } },
            encoder = new { type = "string", @enum = new[] { "auto", "gpu", "cpu" } },
            range = new { type = "string", @enum = new[] { "all", "marked", "custom" } },
            start_seconds = new { type = "number" }, end_seconds = new { type = "number" },
            at_seconds = new { type = "number" }, frame_path = new { type = "string", description = "Salida PNG de preview." },
            open_folder = new { type = "boolean" }, play_when_done = new { type = "boolean" },
            review_cleanup = new { type = "boolean" },
            allow_offline = new { type = "boolean" }, recoverable = new { type = "boolean" }, video_bitrate_mbps = new { type = "integer" },
            audio_bitrate_kbps = new { type = "integer" },
            width = new { type = "integer", minimum = 2, maximum = 8192, description = "Ancho de salida. Indicar también height; conserva la proporción del montaje." },
            height = new { type = "integer", minimum = 2, maximum = 8192, description = "Alto de salida nativa; omitir ambos para usar el lienzo del montaje." } }))
];

static object Schema(object properties, string[]? required = null) =>
    new { type = "object", properties, required = required ?? [], additionalProperties = false };
}
