using System.Text;
using System.Text.Json;

internal static class MgtAuthoringGuide
{
    internal const string ToolName = "mgt_guide";
    private const string Live = "prometheus_live";
    private const string Standalone = "mgt_standalone";
    internal static readonly string[] Targets = [Live, Standalone];

    private sealed record Topic(string? LiveSection, string StandaloneSection, bool Composition = false,
        string? LiveLimit = null);

    private static readonly Dictionary<string, Topic> Topics = new(StringComparer.Ordinal)
    {
        ["text"] = new("text", "text", Composition: true),
        ["motion_2d"] = new("motion-2d", "motion-2d", Composition: true),
        ["images"] = new("images", "images", Composition: true),
        ["subtitles"] = new("subtitles-live", "subtitles-standalone"),
        ["transition_gpu"] = new("transition-gpu", "transition-gpu"),
        ["scene_3d"] = new(null, "scene-3d", Composition: true,
            LiveLimit: "MgtLive rechaza scene3d y los modelos GLB. Prepara la escena en MGT completo y expórtala como MOV ProRes 4444 si necesita alfa."),
        ["animated_media"] = new(null, "animated-media", Composition: true,
            LiveLimit: "MgtLive no admite vídeo, GIF, SVG animado ni Lottie como recursos de una composición. Renderiza el gráfico en MGT completo o coloca el vídeo como medio en el montaje."),
        ["transition_ab"] = new(null, "transition-ab",
            LiveLimit: "Las transiciones personalizadas de Prometheus usan el perfil GPU. La transición A/B por Chromium requiere un anfitrión que implemente ese contrato.")
    };

    internal static string[] TopicNames => Topics.Keys.ToArray();

    internal static string Read(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty("topics", out var topics) || topics.ValueKind != JsonValueKind.Array ||
            topics.GetArrayLength() < 1 || topics.GetArrayLength() > Topics.Count)
            throw new ArgumentException($"Indica de 1 a {Topics.Count} temas en topics.");

        if (arguments.EnumerateObject().Any(property => property.Name is not ("topics" or "target")))
            throw new ArgumentException("Usa solo topics y target para consultar la guía MGT.");

        var target = arguments.TryGetProperty("target", out var requested)
            ? requested.ValueKind == JsonValueKind.String ? requested.GetString() : null
            : Live;
        if (target is not (Live or Standalone))
            throw new ArgumentException("El destino debe ser prometheus_live o mgt_standalone.");

        var selected = new Dictionary<string, Topic>(StringComparer.Ordinal);
        foreach (var item in topics.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } key ||
                !Topics.TryGetValue(key, out var topic))
                throw new ArgumentException("Tema MGT desconocido. Temas disponibles: " + string.Join(", ", TopicNames) + ".");
            selected.TryAdd(key, topic);
        }

        var live = target == Live;
        var guide = new StringBuilder("# Guía MGT para ")
            .AppendLine(live ? "Prometheus MgtLive" : "el editor MGT 1.9.0 completo").AppendLine();
        if (selected.Values.Any(topic => topic.Composition && (!live || topic.LiveSection != null)))
        {
            AppendSection(guide, "scene");
            if (live) AppendSection(guide, "live");
        }

        foreach (var (name, topic) in selected)
        {
            var section = live ? topic.LiveSection : topic.StandaloneSection;
            if (section == null)
            {
                guide.Append("## Compatibilidad de ").AppendLine(name).AppendLine()
                    .AppendLine(topic.LiveLimit).AppendLine();
                continue;
            }
            AppendSection(guide, section);
            if (live && name == "images") AppendSection(guide, "images-live");
        }
        return guide.ToString().TrimEnd();
    }

    private static void AppendSection(StringBuilder guide, string section)
    {
        using var stream = typeof(MgtAuthoringGuide).Assembly.GetManifestResourceStream($"MgtGuides.{section}.md")
            ?? throw new InvalidOperationException($"No se encontró la sección MGT {section}.");
        using var reader = new StreamReader(stream);
        guide.AppendLine(reader.ReadToEnd().Trim()).AppendLine();
    }
}
