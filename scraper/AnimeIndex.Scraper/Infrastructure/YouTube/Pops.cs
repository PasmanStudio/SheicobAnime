using System.Globalization;
using System.Text;
using System.Text.Json;
using AnimeIndex.Scraper.Infrastructure.AiRewrite;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.YouTube;

/// <summary>Un cartel sobre el metraje: qué se ve y desde qué palabras de la narración.</summary>
public sealed class PopSpec
{
    public string At { get; set; } = "";

    /// <summary>
    /// "logo: Netflix" · "poster: Kill la Kill" (anime) · "photo: Fortnite" (juego, disco, obra: su
    /// imagen de Wikipedia) · "score: 100% | reseñas positivas | Rotten Tomatoes" ·
    /// "award: Anime del Año | Crunchyroll Anime Awards 2023" · "count: 20.000.000 | copias vendidas | Cyberpunk 2077".
    /// </summary>
    public string Show { get; set; } = "";
}

/// <summary>Un cartel ya resuelto (imágenes bajadas), como lo recibe Scripts/edit.py.</summary>
public sealed class EditPop
{
    /// <summary>image | score | award | count | end (la pantalla final).</summary>
    public string Kind { get; set; } = "image";
    public int Start { get; set; }
    public int Frames { get; set; }

    /// <summary>Lugar dentro de los que están en pantalla a la vez: 0..Of-1.</summary>
    public int Slot { get; set; }
    public int Of { get; set; } = 1;
    public string? Image { get; set; }
    public string? Logo { get; set; }
    public string? Title { get; set; }
    public string? Detail { get; set; }
    public string? Source { get; set; }
}

/// <summary>"Show" de un cartel ya interpretado.</summary>
public sealed record PopReference(string Kind, string Value, string? Detail = null, string? Source = null)
{
    public static readonly IReadOnlyList<string> Kinds = ["logo", "poster", "photo", "score", "award", "count"];

    /// <summary>Imagen suelta (van varias juntas); los demás son un panel con datos.</summary>
    public bool IsPicture => Kind is "logo" or "poster" or "photo";

    /// <summary>Null si el tipo no existe o no dice nada. Público para tests.</summary>
    public static PopReference? Parse(string show)
    {
        var colon = show.IndexOf(':');
        if (colon < 0) return null;
        var kind = show[..colon].Trim().ToLowerInvariant();
        if (!Kinds.Contains(kind)) return null;
        var rest = show[(colon + 1)..].Trim();
        if (kind is "logo" or "poster" or "photo") return rest.Length > 0 ? new(kind, rest) : null;
        var parts = rest.Split('|', StringSplitOptions.TrimEntries);
        return parts[0].Length == 0 ? null : new(kind, parts[0], Part(1), Part(2));

        string? Part(int i) => parts.Length > i && parts[i].Length > 0 ? parts[i] : null;
    }
}

/// <summary>
/// Elige qué carteles aparecen: lo que hacen las ediciones de referencia del 15-dic-2026
/// cuando nombran Netflix, la nota de Rotten Tomatoes o un premio. Una sola llamada a
/// Gemini con el guion entero; el resultado se valida y queda en el plan.
/// </summary>
public sealed class PopPlanner(GeminiClient gemini, ILogger<PopPlanner> logger)
{
    /// <summary>Carteles juntos en una misma escena.</summary>
    public const int MaxPerScene = 5;

    /// <summary>Lo menos y lo más que queda un cartel en pantalla (s).</summary>
    public const double MinSeconds = 1.6, MaxSeconds = 3.6;

    public async Task PlanAsync(VideoPlan plan, string series, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= ShotDirector.MaxAttempts; attempt++)
        {
            try
            {
                var result = await gemini.GenerateDetailedAsync(
                    "Sos editor de un canal de YouTube sobre anime. Elegís qué imágenes aparecen sobre el video cuando la voz las nombra. Respondés solo JSON.",
                    Prompt(plan, series), useWebSearch: false, ct: ct);
                var count = Apply(plan, Parse(result.Text));
                logger.LogInformation("Carteles ({Model}): {N} en {Scenes} escenas", result.Model, count, plan.Scenes.Count(s => s.Pops is { Count: > 0 }));
                return;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
            {
                logger.LogWarning("Carteles, intento {Attempt}/{Max}: {Error}", attempt, ShotDirector.MaxAttempts, ex.Message);
            }
        }
    }

    private static string Prompt(VideoPlan plan, string series)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Serie: {series}. Video: «{plan.Title}».\n\nGUION:\n");
        for (var i = 0; i < plan.Scenes.Count; i++) sb.Append(CultureInfo.InvariantCulture, $"[{i + 1}] {plan.Scenes[i].Narration}\n");
        sb.Append("""

            Elegí los CARTELES: imágenes que aparecen de golpe encima del video justo cuando la voz nombra algo que existe y se puede mostrar.
            - "logo: Netflix": una plataforma, un estudio, una empresa.
            - "poster: Kill la Kill": OTRO anime que se nombra (no la serie del video, que ya se ve de fondo).
            - "photo: Fortnite": un videojuego, una banda, un disco, una persona: su imagen de Wikipedia. Poné el título exacto del artículo en inglés: «Overwatch (2023 video game)» si hay otros.
            - "score: 100% | reseñas positivas | Rotten Tomatoes": una nota o porcentaje de un sitio.
            - "award: Anime del Año | Crunchyroll Anime Awards 2023": un premio ganado.
            - "count: 20.000.000 | copias vendidas | Cyberpunk 2077": una cifra grande, con el producto al final.
            REGLAS
            1. "at": de 1 a 4 palabras copiadas TAL CUAL de esa escena, donde se nombra.
            2. Los datos, EXACTAMENTE los de la frase: no agregues cifras, años ni premios que no diga.
            3. Si la frase enumera cosas (tres juegos, dos animes), un cartel por CADA una, sin saltear ninguna, cada uno con su "at".
            4. Cada logo, póster o foto una sola vez en todo el video, la primera vez que importa. Entre 10 y 18 carteles en un video de 10 minutos.
            5. NADA en las escenas que cuentan una historia o una emoción, ni en las primeras 3 escenas.

            Formato: {"pops":[{"n":21,"at":"cien por ciento","show":"score: 100% | reseñas positivas | Rotten Tomatoes"}, …]}
            """);
        return sb.ToString();
    }

    /// <summary>Respuesta → (escena, cartel). Público para tests.</summary>
    public static List<(int Scene, PopSpec Pop)> Parse(string json)
    {
        using var doc = JsonDocument.Parse(GeminiClient.StripCodeFences(json));
        var list = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
            : doc.RootElement.TryGetProperty("pops", out var p) && p.ValueKind == JsonValueKind.Array ? p
            : throw new InvalidDataException("la respuesta no trae \"pops\"");
        var result = new List<(int, PopSpec)>();
        foreach (var item in list.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("n", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var scene)
                && item.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.String
                && item.TryGetProperty("show", out var show) && show.ValueKind == JsonValueKind.String)
                result.Add((scene, new PopSpec { At = at.GetString()!.Trim(), Show = show.GetString()!.Trim() }));
        return result;
    }

    /// <summary>
    /// Deja en el plan los carteles válidos: tipo conocido, palabras que están en la frase,
    /// ninguno repetido y ninguno en una historia (<see cref="VideoTopic.Story"/>). Un panel va
    /// solo. Devuelve cuántos quedaron. Público para tests.
    /// </summary>
    public static int Apply(VideoPlan plan, IEnumerable<(int Scene, PopSpec Pop)> proposed)
    {
        foreach (var s in plan.Scenes) s.Pops = null;
        var seen = new HashSet<string>();
        var total = 0;
        foreach (var (n, pop) in proposed.OrderBy(x => x.Scene))
        {
            if (n < 1 || n > plan.Scenes.Count || PopReference.Parse(pop.Show) is not { } r) continue;
            if ((plan.Topics ?? []).Any(t => t.Story && n >= t.From && n <= t.To)) continue;
            var scene = plan.Scenes[n - 1];
            if (ShotDirector.FindWords(ShotTiming.Tokens(scene.Narration), ShotTiming.Tokens(pop.At), 0) is null) continue;
            var list = scene.Pops ?? [];
            if (list.Count >= MaxPerScene || list.Count > 0 && (!r.IsPicture || !PopReference.Parse(list[0].Show)!.IsPicture)) continue;
            if (!seen.Add($"{(r.IsPicture ? "" : r.Kind)}:{string.Join(' ', ShotTiming.Tokens($"{r.Value} {(r.IsPicture ? "" : r.Detail)}"))}")) continue;
            list.Add(pop);
            scene.Pops = list;
            total++;
        }
        return total;
    }

    /// <summary>
    /// Donde hay un cartel no va además una tarjeta de texto, un logo o un póster a pantalla
    /// completa: abajo del cartel sigue el metraje. Público para tests.
    /// </summary>
    public static void ClearBehind(VideoPlan plan)
    {
        foreach (var shot in plan.Scenes.Where(s => s.Pops is { Count: > 0 }).SelectMany(s => s.Shots ?? []))
            if (ShotReference.Parse(shot.Show).Kind is ShotKind.Card or ShotKind.Logo or ShotKind.Poster or ShotKind.Photo)
                shot.Show = "scene: ";
    }

    /// <summary>
    /// Cuándo entra y sale cada cartel de una escena, en segundos del video: entran con su
    /// palabra y salen todos juntos. <paramref name="next"/> es dónde empieza el próximo cartel
    /// de otra escena: no se pisan. Público para tests.
    /// </summary>
    public static (double Start, double End) Window(double at, double lastAt, double sceneEnd, double next)
    {
        var end = Math.Max(lastAt + MinSeconds, Math.Min(sceneEnd + 0.4, lastAt + MaxSeconds));
        return (at, Math.Max(at + 0.5, Math.Min(end, next - 0.1)));
    }
}
