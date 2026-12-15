using System.Globalization;
using System.Text;
using System.Text.Json;
using AnimeIndex.Scraper.Infrastructure.AiRewrite;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.YouTube;

/// <summary>
/// Elige qué va en las miniaturas estilo afiche (<see cref="ThumbnailPoster"/>): los planos del
/// catálogo y los textos. Una llamada a Gemini; queda en el plan y se puede corregir a mano.
/// </summary>
public sealed class PosterPlanner(GeminiClient gemini, ILogger<PosterPlanner> logger)
{
    public async Task PlanAsync(VideoPlan plan, SeriesCatalog catalog, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= ShotDirector.MaxAttempts; attempt++)
        {
            try
            {
                var result = await gemini.GenerateDetailedAsync(
                    "Diseñás miniaturas para un canal de YouTube de anime en español. Que den ganas de hacer clic sin mentir. Respondés solo JSON.",
                    Prompt(plan, catalog), useWebSearch: false, ct: ct);
                var posters = Parse(result.Text, catalog);
                (plan.Thumbnail ??= new VideoThumbnail()).Posters = posters;
                logger.LogInformation("Miniaturas ({Model}): {Posters}", result.Model, string.Join(" · ", posters.Select(p => $"«{p.Kicker} {p.Text}» [{string.Join(", ", p.Shots)}]")));
                return;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
            {
                logger.LogWarning("Miniaturas, intento {Attempt}/{Max}: {Error}", attempt, ShotDirector.MaxAttempts, ex.Message);
            }
        }
    }

    private static string Prompt(VideoPlan plan, SeriesCatalog catalog)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Serie: {catalog.Series}. Título del video: «{plan.Title}».\n\nGUION:\n");
        foreach (var s in plan.Scenes) sb.Append(s.Narration).Append('\n');
        sb.Append("\nPLANOS DISPONIBLES (id [duración] {personajes} qué se ve):\n").Append(catalog.ToPromptText());
        sb.Append("""

            Proponé 3 miniaturas DISTINTAS entre sí (otro plano, otro texto), la mejor primero. Cada una:
            - "shots": 1 plano, o 2 si el video trata de un enfrentamiento o una relación (van enfrentados). SIEMPRE primer plano
              de UNA cara de frente, grande, con emoción fuerte (miedo, furia, llanto, sangre, sorpresa), de un protagonista
              de ESTE video. Nada de planos generales, de espaldas, borrosos, oscuros o casi blancos.
            - "kicker": línea chica de arriba, 1 a 3 palabras.
            - "text": el gancho, 1 a 3 palabras, con UNA entre *asteriscos* (la más fuerte). Se lee a continuación de "kicker".
              Ejemplos: "¿Por qué King" + "la *perdió*?"; "El rey mago" + "*mintió*"; "Yuno era un" + "*príncipe*".
            - "ribbon": cinta roja, 2 a 5 palabras que suman curiosidad ("lo que la serie no muestra", "¡desde el ep. 1!"). Null con 2 planos.
            - "inset": plano de UN objeto o detalle que sea la prueba (una corona, una flor, una carta); va chico, marcado con un
              círculo rojo. Null si no hay uno claro.
            - "color": red, purple o blue.
            No repitas palabras del título. Todo lo que insinúes tiene que estar respondido en el guion.

            Formato: {"posters":[{"shots":["…"],"kicker":"…","text":"…","ribbon":"…","inset":"…","color":"red"}, …]}
            """);
        return sb.ToString();
    }

    /// <summary>Respuesta → miniaturas con planos que existen y sirven. Público para tests.</summary>
    public static List<VideoPoster> Parse(string json, SeriesCatalog catalog)
    {
        using var doc = JsonDocument.Parse(GeminiClient.StripCodeFences(json));
        var list = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
            : doc.RootElement.TryGetProperty("posters", out var p) && p.ValueKind == JsonValueKind.Array ? p
            : throw new InvalidDataException("la respuesta no trae \"posters\"");
        bool Works(string? id) => id is not null && catalog.Find(ThumbnailPlanner.ParseShot(id).Id) is { Desc: not null, Usable: not false };
        static string? Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Trim() is { Length: > 0 } s ? s : null;
        var result = new List<VideoPoster>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("shots", out var shots) || shots.ValueKind != JsonValueKind.Array) continue;
            var ids = shots.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!.Trim()).Where(Works).Distinct().Take(2).ToList();
            if (ids.Count == 0 || Text(item, "text") is not { } text) continue;
            var inset = Text(item, "inset");
            result.Add(new VideoPoster
            {
                Shots = ids, Kicker = Text(item, "kicker"), Text = text, Ribbon = Text(item, "ribbon"),
                Inset = Works(inset) ? inset : null, Color = Text(item, "color"),
            });
        }
        return result.Count > 0 ? result.Take(3).ToList() : throw new InvalidDataException("ninguna miniatura válida");
    }
}
