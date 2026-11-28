using System.Globalization;
using System.Text;
using System.Text.Json;
using AnimeIndex.Scraper.Infrastructure.AiRewrite;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.YouTube;

/// <summary>Una toma tal como la propone el director, antes de validar.</summary>
public sealed record DirectorShot(string At, string Show, string? Card = null);

/// <summary>Algo que la validación tuvo que corregir o descartar (va al reporte).</summary>
public sealed record DirectorIssue(int Scene, string At, string Show, string Problem);

public sealed record DirectorOutcome(IReadOnlyList<DirectorIssue> Issues, int Shots, int Planos, int Gaps);

/// <summary>
/// El director de tomas: con el guion ENTERO y el catálogo de la serie (texto),
/// Gemini elige para cada frase el plano que muestra lo que se dice (quién, qué
/// pasa, dónde, el tono), o el póster / la tarjeta / el retrato cuando corresponde,
/// y marca los huecos donde el catálogo no tiene nada de eso (van con tarjeta, nunca
/// con un plano de relleno). Reemplaza la elección por tipo de toma + CLIP
/// texto→imagen (precisión 0,2–0,7 medida el 27-nov-2026).
///
/// La respuesta se valida en código (<see cref="Apply"/>): ids que existen y son
/// usables, ningún plano dos veces (ni el mismo momento en otra fuente), cada
/// <c>at</c> copiado de la narración. El resultado son los <c>shots</c> de siempre
/// (<c>plano:&lt;id&gt;</c> es un tipo más): la sincronía por palabra no cambia, y el
/// plan queda guardado para re-renderizar sin volver a llamar a Gemini.
/// </summary>
public sealed class ShotDirector(GeminiClient gemini, ILogger<ShotDirector> logger)
{
    /// <summary>Escenas por llamada: un video de 8 min (≈150 escenas) son 3 llamadas.</summary>
    public const int ScenesPerCall = 55;

    /// <summary>Intentos por tramo cuando la respuesta no es JSON válido.</summary>
    public const int MaxAttempts = 3;

    public async Task<DirectorOutcome> DirectAsync(VideoPlan plan, SeriesCatalog catalog, CancellationToken ct)
    {
        var proposal = new Dictionary<int, List<DirectorShot>>();
        var catalogText = catalog.ToPromptText();
        var used = new List<string>();
        var presented = new List<string>();
        for (var from = 0; from < plan.Scenes.Count; from += ScenesPerCall)
        {
            var to = Math.Min(plan.Scenes.Count, from + ScenesPerCall);
            var prompt = Prompt(plan, catalog, catalogText, from, to, used, presented);
            // Los modelos chicos a veces cortan o rompen el JSON: se reintenta el tramo; si
            // vuelve a fallar, sus escenas quedan sin propuesta (Apply las cubre con un hueco).
            Dictionary<int, List<DirectorShot>>? part = null;
            for (var attempt = 1; attempt <= MaxAttempts && part is null; attempt++)
            {
                var result = await gemini.GenerateDetailedAsync(System, prompt, useWebSearch: false, ct: ct);
                try
                {
                    part = ParseResponse(result.Text);
                    logger.LogInformation("Director ({Model}): escenas {From}-{To}, {Shots} tomas propuestas",
                        result.Model, from + 1, to, part.Values.Sum(v => v.Count));
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException)
                {
                    logger.LogWarning("Director ({Model}): escenas {From}-{To}, respuesta inválida (intento {Attempt}/{Max}): {Error}",
                        result.Model, from + 1, to, attempt, MaxAttempts, ex.Message);
                }
            }
            if (part is null) continue;
            foreach (var (scene, shots) in part.Where(p => p.Key > from && p.Key <= to))
            {
                proposal[scene] = shots;
                foreach (var s in shots)
                {
                    var r = s.Show.Trim();
                    if (r.StartsWith("plano:", StringComparison.OrdinalIgnoreCase)) used.Add(r[6..].Trim());
                    else if (ShotReference.Parse(r) is { Kind: ShotKind.Character } c) presented.AddRange(c.Names);
                }
            }
        }
        var outcome = Apply(plan, proposal, catalog);
        logger.LogInformation("Director: {Shots} tomas, {Planos} planos del catálogo, {Gaps} huecos, {Issues} correcciones",
            outcome.Shots, outcome.Planos, outcome.Gaps, outcome.Issues.Count);
        return outcome;
    }

    private const string System = """
        Sos el director de montaje de un canal de YouTube sobre anime. Elegís qué se ve en cada frase de la narración
        para que la imagen MUESTRE lo que se está diciendo: el personaje del que se habla haciendo lo que se cuenta, el
        lugar, el momento, la emoción. Trabajás solo con el catálogo de planos que te dan. Respondés solo JSON.
        """;

    /// <summary>El pedido de un tramo de escenas. Público para tests.</summary>
    public static string Prompt(VideoPlan plan, SeriesCatalog catalog, string catalogText, int from, int to,
        IReadOnlyCollection<string> used, IReadOnlyCollection<string> presented)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"""
            Serie: {catalog.Series}. Video: «{plan.Title}».

            CATÁLOGO: planos de los videos oficiales. Cada línea: id [duración] {"{"}personajes{"}"} qué se ve | lugar | tono | texto en pantalla.

            {catalogText}

            REGLAS
            1. Cada escena es una lista de tomas en orden. Cada toma: "at" = de 1 a 4 palabras copiadas TAL CUAL de esa
               escena, donde empieza la toma (la primera toma empieza con las primeras palabras); "show" = qué se ve.
            2. Un corte cada 8 a 12 palabras (3 a 4 segundos). Nunca más de 15 palabras sin cortar.
            3. "show" puede ser:
               - "plano:<id>" — un plano del catálogo que muestre lo que dice ESA frase. Si se habla de un personaje, un
                 plano donde aparece haciendo algo que tenga que ver; si se habla de un lugar o una acción, ese lugar o
                 esa acción; si es una emoción, un plano con ese tono. Preferí los planos del video del que se está
                 hablando (la temporada, el videoclip).
               - "character: Nombre" — el retrato oficial. Solo la primera vez que se presenta a un personaje, o si
                 ningún plano lo muestra.
               - "poster: Título" — el póster de una serie o temporada cuando se la nombra.
               - "card: Título | subtítulo" — un dato: fecha, cifra, premio, cita, nombre de un tema.
               - "gap: lo que habría que ver" — cuando el catálogo NO tiene nada que muestre esa frase. Agregá "card"
                 con el texto de la tarjeta que va en su lugar ("Título | subtítulo"). Nunca uses un plano que no tiene
                 que ver solo para llenar: es mejor declarar el hueco.
            4. Ningún plano se repite en todo el video. Los ids tienen que existir en el catálogo.

            """);
        if (used.Count > 0) sb.Append("Planos ya usados en escenas anteriores (no los repitas): ").Append(string.Join(", ", used)).Append("\n");
        if (presented.Count > 0) sb.Append("Personajes ya presentados con su retrato: ").Append(string.Join(", ", presented.Distinct())).Append("\n");
        sb.Append(CultureInfo.InvariantCulture, $"\nGUION (escenas {from + 1} a {to} de {plan.Scenes.Count}):\n\n");
        for (var i = from; i < to; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"[{i + 1}] {plan.Scenes[i].Narration}\n");
            // Lo que ya marcaron el storyboard y el detector de menciones (pósters, tarjetas, retratos): pistas.
            var hints = (plan.Scenes[i].Shots ?? []).Select(s => s.Show).Where(s => !s.StartsWith("scene:", StringComparison.OrdinalIgnoreCase)
                && !s.StartsWith("plano:", StringComparison.OrdinalIgnoreCase)).ToList();
            if (hints.Count > 0) sb.Append("    pistas: ").Append(string.Join(" · ", hints)).Append('\n');
        }
        sb.Append($$"""

            Formato: {"scenes":[{"n":{{from + 1}},"shots":[{"at":"…","show":"plano:…"},{"at":"…","show":"gap: …","card":"…"}]}, …]}
            Una entrada por escena, de la {{from + 1}} a la {{to}}.
            """);
        return sb.ToString();
    }

    /// <summary>
    /// Respuesta → tomas propuestas por escena (1..n). Acepta {"scenes":[…]} o la
    /// lista sola, con el número en "n" o "scene". Público para tests.
    /// </summary>
    public static Dictionary<int, List<DirectorShot>> ParseResponse(string json)
    {
        var result = new Dictionary<int, List<DirectorShot>>();
        using var doc = JsonDocument.Parse(GeminiClient.StripCodeFences(json));
        var scenes = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
            : doc.RootElement.TryGetProperty("scenes", out var s) && s.ValueKind == JsonValueKind.Array ? s
            : throw new InvalidDataException("la respuesta del director no trae \"scenes\"");
        foreach (var scene in scenes.EnumerateArray())
        {
            if (scene.ValueKind != JsonValueKind.Object) continue;
            var n = Int(scene, "n") ?? Int(scene, "scene");
            if (n is null || !scene.TryGetProperty("shots", out var shots) || shots.ValueKind != JsonValueKind.Array) continue;
            var list = new List<DirectorShot>();
            foreach (var shot in shots.EnumerateArray())
            {
                if (shot.ValueKind != JsonValueKind.Object) continue;
                var at = Str(shot, "at");
                var show = Str(shot, "show");
                if (string.IsNullOrWhiteSpace(at) || string.IsNullOrWhiteSpace(show)) continue;
                list.Add(new DirectorShot(at.Trim(), show.Trim(), Str(shot, "card")?.Trim() is { Length: > 0 } c ? c : null));
            }
            result[n.Value] = list;
        }
        return result;
    }

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// Valida la propuesta y la escribe en <see cref="VideoScene.Shots"/>. En cada escena:
    ///   - "at" tiene que estar en la narración, en orden; si no, la toma se descarta
    ///     (la primera, sin ancla, arranca con la escena igual);
    ///   - "plano:" tiene que existir, ser usable y no haberse usado (tampoco su mismo
    ///     momento en otra fuente); si no, se descarta;
    ///   - un personaje ya presentado que vuelve como "character:" pasa a un plano sin
    ///     usar donde aparece, si lo hay (si no, sigue como retrato: el render lo repite);
    ///   - "gap:" queda como tarjeta (la que propuso el director, o el arte de la serie)
    ///     y el hueco se anota en la toma (<see cref="VideoShotSpec.Gap"/>);
    ///   - "scene:" (sin plano) es un hueco: no hay CLIP que elija por descripción.
    /// Una escena sin ninguna toma válida va con el arte de la serie, anotada como hueco.
    /// Público para tests: no hace red.
    /// </summary>
    public static DirectorOutcome Apply(VideoPlan plan, IReadOnlyDictionary<int, List<DirectorShot>> proposal, SeriesCatalog catalog)
    {
        var issues = new List<DirectorIssue>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedMoments = new HashSet<int>();
        var presented = new List<string>();
        int planos = 0, gaps = 0, total = 0;

        bool TryTake(CatalogShot shot)
        {
            if (usedIds.Contains(shot.Id) || usedMoments.Contains(shot.Moment)) return false;
            usedIds.Add(shot.Id);
            usedMoments.Add(shot.Moment);
            return true;
        }

        for (var i = 0; i < plan.Scenes.Count; i++)
        {
            var scene = plan.Scenes[i];
            var words = ShotTiming.Tokens(scene.Narration);
            var result = new List<VideoShotSpec>();
            var fromWord = 0;
            foreach (var p in proposal.GetValueOrDefault(i + 1) ?? [])
            {
                void Drop(string why) => issues.Add(new DirectorIssue(i + 1, p.At, p.Show, why));

                var at = p.At;
                // Después de la primera, cada toma tiene que empezar DESPUÉS de la anterior.
                var word = FindWords(words, ShotTiming.Tokens(p.At), result.Count == 0 ? 0 : fromWord + 1);
                if (word is null)
                {
                    if (result.Count > 0) { Drop("«at» no está en la narración después de la toma anterior: descartada"); continue; }
                    at = FirstWords(scene.Narration);
                    issues.Add(new DirectorIssue(i + 1, p.At, p.Show, $"«at» no está en la narración: arranca con la escena («{at}»)"));
                    word = 0;
                }

                VideoShotSpec? spec = null;
                var show = p.Show.Trim();
                if (show.StartsWith("plano:", StringComparison.OrdinalIgnoreCase))
                {
                    var id = show[6..].Trim();
                    var shot = catalog.Find(id);
                    if (shot is null) { Drop($"el plano «{id}» no existe en el catálogo"); continue; }
                    if (shot.Desc is null || shot.Usable == false) { Drop($"el plano «{id}» no es usable"); continue; }
                    if (!TryTake(shot)) { Drop($"el plano «{id}» ya se usó (o el mismo momento en otra fuente)"); continue; }
                    spec = new VideoShotSpec { At = at, Show = $"plano: {shot.Id}" };
                    planos++;
                }
                else if (show.StartsWith("gap:", StringComparison.OrdinalIgnoreCase))
                {
                    spec = Gap(at, show[4..].Trim(), p.Card);
                }
                else
                {
                    var r = ShotReference.Parse(show);
                    if (r.Kind == ShotKind.Scene)
                        spec = Gap(at, r.Value, p.Card);
                    else if (r.Kind == ShotKind.Character && r.Names.Count > 0
                             && r.Names.All(n => presented.Any(x => VideoRenderService.SameCharacter(x, n))))
                    {
                        // Ya presentado: un plano donde aparece, sin usar.
                        var name = r.Names[0];
                        var appears = catalog.Usable.FirstOrDefault(s =>
                            s.Chars.Any(c => VideoRenderService.SameCharacter(c, name)) && !usedIds.Contains(s.Id) && !usedMoments.Contains(s.Moment));
                        if (appears is not null && TryTake(appears))
                        {
                            spec = new VideoShotSpec { At = at, Show = $"plano: {appears.Id}" };
                            planos++;
                            issues.Add(new DirectorIssue(i + 1, p.At, p.Show, $"{name} ya presentado: va el plano {appears.Id} donde aparece"));
                        }
                        else spec = new VideoShotSpec { At = at, Show = show };
                    }
                    else
                    {
                        if (r.Kind == ShotKind.Character) presented.AddRange(r.Names);
                        spec = new VideoShotSpec { At = at, Show = show };
                    }
                }
                if (spec.Gap is not null) gaps++;
                result.Add(spec);
                fromWord = word.Value;
            }
            if (result.Count == 0)
            {
                result.Add(new VideoShotSpec { At = FirstWords(scene.Narration), Show = "keyart", Gap = "el director no dejó ninguna toma válida" });
                issues.Add(new DirectorIssue(i + 1, "", "", "sin tomas válidas: arte de la serie"));
                gaps++;
            }
            total += result.Count;
            scene.Shots = result;
        }
        plan.Catalog = catalog.Series;
        return new DirectorOutcome(issues, total, planos, gaps);
    }

    private static VideoShotSpec Gap(string at, string what, string? card)
    {
        var show = card is { Length: > 0 } ? "card: " + card.Replace("card:", "", StringComparison.OrdinalIgnoreCase).Trim() : "keyart";
        return new VideoShotSpec { At = at, Show = show, Gap = what.Length > 0 ? what : "sin descripción" };
    }

    /// <summary>Índice de la secuencia <paramref name="target"/> en <paramref name="words"/> desde <paramref name="from"/>, o null.</summary>
    public static int? FindWords(IReadOnlyList<string> words, IReadOnlyList<string> target, int from)
    {
        if (target.Count == 0) return null;
        for (var i = Math.Max(0, from); i + target.Count <= words.Count; i++)
            if (Enumerable.Range(0, target.Count).All(k => words[i + k] == target[k]))
                return i;
        return null;
    }

    /// <summary>Las primeras tres palabras de la narración, tal como están escritas.</summary>
    public static string FirstWords(string narration) =>
        string.Join(' ', narration.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(3)).Trim('¿', '¡', '"', '«', '»', ',', '.');

    /// <summary>
    /// director.md, parte del director: cada frase con lo que se ve (y, si es un plano,
    /// qué muestra según el catálogo), los huecos y las correcciones de la validación.
    /// Se puede regenerar desde el plan y el catálogo: <paramref name="issues"/> es opcional.
    /// Público para tests.
    /// </summary>
    public static string Report(VideoPlan plan, SeriesCatalog catalog, IReadOnlyList<DirectorIssue>? issues = null)
    {
        var shots = plan.Scenes.SelectMany(s => s.Shots ?? []).ToList();
        var planos = shots.Count(s => ShotReference.Parse(s.Show).Kind == ShotKind.Plano);
        var gaps = shots.Where(s => s.Gap is not null).ToList();
        var sb = new StringBuilder("# Director de tomas\n\n");
        sb.Append(CultureInfo.InvariantCulture,
            $"Catálogo **{catalog.Series}**: {catalog.Usable.Count()} planos usables de {catalog.Sources.Count} videos. ");
        sb.Append(CultureInfo.InvariantCulture,
            $"Tomas: {shots.Count} — {planos} planos del catálogo ({Pct(planos, shots.Count)}), {gaps.Count} huecos ({Pct(gaps.Count, shots.Count)}).\n\n");
        sb.Append("## Frase → toma\n\n");
        for (var i = 0; i < plan.Scenes.Count; i++)
        {
            var scene = plan.Scenes[i];
            sb.Append(CultureInfo.InvariantCulture, $"**{i + 1}.** {scene.Narration}\n\n");
            foreach (var s in scene.Shots ?? [])
            {
                var r = ShotReference.Parse(s.Show);
                sb.Append(CultureInfo.InvariantCulture, $"- «{s.At}» → ");
                if (r.Kind == ShotKind.Plano && catalog.Find(r.Value) is { } shot)
                {
                    var source = catalog.SourceOf(shot);
                    sb.Append(CultureInfo.InvariantCulture, $"`{shot.Id}` ({source?.Label ?? shot.Source}, {shot.Start:F1}s): ");
                    if (shot.Chars.Count > 0) sb.Append('{').Append(string.Join(", ", shot.Chars)).Append("} ");
                    sb.Append(shot.Desc);
                }
                else sb.Append('`').Append(s.Show).Append('`');
                if (s.Gap is not null) sb.Append(" — **hueco:** ").Append(s.Gap);
                sb.Append('\n');
            }
            sb.Append('\n');
        }
        sb.Append("## Huecos\n\n");
        foreach (var (s, scene) in plan.Scenes.SelectMany((sc, i) => (sc.Shots ?? []).Where(x => x.Gap is not null).Select(x => (x, i + 1))))
            sb.Append(CultureInfo.InvariantCulture, $"- esc {scene} «{s.At}»: {s.Gap} → `{s.Show}`\n");
        if (gaps.Count == 0) sb.Append("- ninguno\n");
        if (issues is { Count: > 0 })
        {
            sb.Append("\n## Correcciones de la validación\n\n");
            foreach (var x in issues)
                sb.Append(CultureInfo.InvariantCulture, $"- esc {x.Scene} «{x.At}» `{x.Show}`: {x.Problem}\n");
        }
        return sb.ToString();
    }

    private static string Pct(int a, int b) => b == 0 ? "0%" : (100.0 * a / b).ToString("F0", CultureInfo.InvariantCulture) + "%";
}
