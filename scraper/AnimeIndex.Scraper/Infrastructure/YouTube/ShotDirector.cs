using System.Globalization;
using System.Text;
using System.Text.Json;
using AnimeIndex.Scraper.Infrastructure.AiRewrite;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.YouTube;

/// <summary>Una toma tal como la propone el director, antes de validar.</summary>
/// <param name="Alternatives">Otros planos que también sirven, de mejor a peor: si el elegido ya se usó, va el primero libre.</param>
public sealed record DirectorShot(string At, string Show, string? Card = null, IReadOnlyList<string>? Alternatives = null);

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
    /// <summary>Escenas por llamada: un video de 9 min (≈150 escenas) son 4 llamadas.</summary>
    public const int ScenesPerCall = 40;

    /// <summary>Escenas entre un dato en pantalla y el siguiente.</summary>
    public const int MinScenesBetweenCards = 4;

    /// <summary>Palabras que dura como mínimo cada toma mientras se cuenta una historia.</summary>
    public const int StoryWordsPerShot = 8;

    /// <summary>Escenas entre un plano de la historia y su vuelta.</summary>
    public const int MinScenesBeforeReturn = 3;

    /// <summary>Intentos por tramo cuando la respuesta no es JSON válido.</summary>
    public const int MaxAttempts = 3;

    /// <param name="only">Vuelve a dirigir solo estas escenas (1..n, inclusive) y deja las demás como están.</param>
    public async Task<DirectorOutcome> DirectAsync(VideoPlan plan, SeriesCatalog catalog, CancellationToken ct, (int From, int To)? only = null)
    {
        var proposal = only is null ? [] : Current(plan).Where(p => p.Key < only.Value.From || p.Key > only.Value.To).ToDictionary();
        // Se dirige de cero; lo que no es un plano (pósters, tarjetas) queda como pista.
        foreach (var scene in plan.Scenes)
            if (only is not { } o || plan.Scenes.IndexOf(scene) + 1 >= o.From && plan.Scenes.IndexOf(scene) + 1 <= o.To)
                scene.Shots = scene.Shots?.Where(s => ShotReference.Parse(s.Show).Kind != ShotKind.Plano).ToList();
        if (plan.Topics is not { Count: > 0 }) plan.Topics = await TopicsAsync(plan, catalog, ct);
        var reserved = only is null ? await ReserveAsync(plan, catalog, ct) : [];
        var focus = new ShotFocus(plan, catalog, reserved);
        var used = proposal.Values.SelectMany(v => v).Where(s => s.Show.StartsWith("plano:", StringComparison.OrdinalIgnoreCase)).Select(s => PlanoId(s.Show)).ToList();
        var presented = proposal.Values.SelectMany(v => v).Select(s => ShotReference.Parse(s.Show)).Where(r => r.Kind == ShotKind.Character).SelectMany(r => r.Names).ToList();
        var end = Math.Min(only?.To ?? plan.Scenes.Count, plan.Scenes.Count);
        for (var from = (only?.From ?? 1) - 1; from < end; from += ScenesPerCall)
        {
            var to = Math.Min(end, from + ScenesPerCall);
            // Cada tramo ve solo los planos libres: ni los ya usados ni los reservados para otras escenas.
            var elsewhere = reserved.Where(r => r.Key <= from || r.Key > to).SelectMany(r => r.Value);
            // Lo de una historia ya contada se vuelve a ofrecer: ahora se la comenta.
            var gone = used.Where(id => catalog.Find(id) is not { } s || !Enumerable.Range(from, to - from).Any(i => focus.CanReturn(i, s)));
            var hidden = gone.Concat(elsewhere).Concat(focus.HiddenFor(from, to)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var prompt = Prompt(plan, catalog, catalog.ToPromptText(hidden), from, to, presented, reserved);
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
        var outcome = Apply(plan, proposal, catalog, reserved);
        logger.LogInformation("Director: {Shots} tomas, {Planos} planos del catálogo, {Gaps} huecos, {Issues} correcciones",
            outcome.Shots, outcome.Planos, outcome.Gaps, outcome.Issues.Count);
        return outcome;
    }

    /// <summary>
    /// Pasada previa con el guion entero: qué planos muestran EXACTAMENTE un momento que
    /// se cuenta (la rosa, el desmayo, la despedida). Quedan reservados para esa escena; sin
    /// esto las frases genéricas del principio los gastaban (15-dic-2026: King despertando
    /// salió 25 escenas antes de que se contara). Si falla, se dirige sin reservas.
    /// </summary>
    private async Task<Dictionary<int, List<string>>> ReserveAsync(VideoPlan plan, SeriesCatalog catalog, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                var result = await gemini.GenerateDetailedAsync(System, ReservePrompt(plan, catalog), useWebSearch: false, ct: ct);
                var reserved = ParseReserved(result.Text, catalog, plan.Scenes.Count);
                logger.LogInformation("Director ({Model}): {Shots} planos reservados para {Scenes} momentos de la historia",
                    result.Model, reserved.Values.Sum(v => v.Count), reserved.Count);
                return reserved;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
            {
                logger.LogWarning("Reserva de planos, intento {Attempt}/{Max}: {Error}", attempt, MaxAttempts, ex.Message);
            }
        }
        return [];
    }

    private static string ReservePrompt(VideoPlan plan, SeriesCatalog catalog)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"""
            Serie: {catalog.Series}. Video: «{plan.Title}».

            CATÁLOGO: planos de los videos oficiales. Cada línea: id [duración] {"{"}personajes{"}"} qué se ve | lugar | tono.

            {catalog.ToPromptText()}

            GUION COMPLETO:

            """);
        for (var i = 0; i < plan.Scenes.Count; i++) sb.Append(CultureInfo.InvariantCulture, $"[{i + 1}] {plan.Scenes[i].Narration}\n");
        sb.Append("""

            Antes de montar el video, reservá los planos CLAVE: los que muestran exactamente un hecho, un objeto o un momento
            que una escena del guion cuenta (alguien entrega una flor, se despierta herido, pinta un abrigo, se despide, muere).
            Los planos de un mismo video están en el orden en que pasan: si el guion cuenta esa historia, seguí ese orden.
            De 1 a 3 planos por escena, el mejor primero. Un plano va a UNA sola escena: la que mejor lo cuenta.
            No reserves nada para frases generales, opiniones, datos o preguntas.

            Formato: {"scenes":[{"n":104,"ids":["…","…"]}, …]}
            """);
        return sb.ToString();
    }

    /// <summary>
    /// Pasada previa: de qué habla cada tramo del guion y qué videos del catálogo lo muestran.
    /// Con eso (<see cref="ShotFocus"/>) ni la elección ni el relleno se van de tema. Si
    /// falla, se dirige sin temas, como antes.
    /// </summary>
    private async Task<List<VideoTopic>?> TopicsAsync(VideoPlan plan, SeriesCatalog catalog, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                var result = await gemini.GenerateDetailedAsync(System, TopicsPrompt(plan, catalog), useWebSearch: false, ct: ct);
                var topics = ParseTopics(result.Text, catalog, plan.Scenes.Count);
                logger.LogInformation("Director ({Model}): {N} temas: {Topics}", result.Model, topics.Count, string.Join("; ", topics.Select(t =>
                    $"{t.From}-{t.To} {t.About} [{string.Join(", ", t.Sources)}]{(t.Story ? " HISTORIA" : "")}")));
                return topics;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
            {
                logger.LogWarning("Temas del guion, intento {Attempt}/{Max}: {Error}", attempt, MaxAttempts, ex.Message);
            }
        }
        return null;
    }

    private static string TopicsPrompt(VideoPlan plan, SeriesCatalog catalog)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Serie: {catalog.Series}. Video: «{plan.Title}».\n\nVIDEOS OFICIALES DISPONIBLES (id: qué es, planos, quiénes aparecen):\n");
        foreach (var s in catalog.Sources)
        {
            var shots = catalog.Usable.Where(x => x.Source == s.Id).ToList();
            if (shots.Count == 0) continue;
            var who = shots.SelectMany(x => x.Chars).GroupBy(c => c).OrderByDescending(g => g.Count()).Take(6).Select(g => $"{g.Key} ({g.Count()})");
            sb.Append(CultureInfo.InvariantCulture, $"{s.Id}: {s.Label ?? s.Kind}, {shots.Count} planos; {string.Join(", ", who)}. Ejemplo: {shots[shots.Count / 2].Desc}\n");
        }
        sb.Append("\nGUION:\n");
        for (var i = 0; i < plan.Scenes.Count; i++) sb.Append(CultureInfo.InvariantCulture, $"[{i + 1}] {plan.Scenes[i].Narration}\n");
        sb.Append($$"""

            Dividí el guion en tramos seguidos según de QUÉ se habla, para que la imagen no se vaya de tema. Por cada tramo:
            - "from" y "to": primera y última escena. Los tramos cubren de la 1 a la {{plan.Scenes.Count}} sin huecos ni superposiciones, en orden.
            - "about": el tema en pocas palabras.
            - "sources": TODOS los videos de la lista que muestran eso, el más directo primero. Si se habla del videojuego,
              los del videojuego; de una temporada, los de esa temporada; del equipo, los detrás de escena; de un videoclip, SOLO ese videoclip.
            - "characters": los personajes de los que trata el tramo (nombre exacto de la lista). Vacío si no trata de ninguno.
            - "story": true SOLO si el tramo cuenta, paso a paso, lo que pasa en UNO de esos videos (la trama de un videoclip).
              Los comentarios u opiniones sobre esa historia, antes o después, son otro tramo con "story": false.
            Cortá cada vez que cambia el tema, aunque el tramo quede de 3 escenas.

            Formato: {"topics":[{"from":1,"to":6,"about":"…","sources":["…"],"characters":["…"],"story":false}, …]}
            """);
        return sb.ToString();
    }

    /// <summary>
    /// Respuesta → temas: solo fuentes que existen, sin pisarse entre sí, y una historia
    /// solo si tiene fuente. Público para tests.
    /// </summary>
    public static List<VideoTopic> ParseTopics(string json, SeriesCatalog catalog, int scenes)
    {
        using var doc = JsonDocument.Parse(GeminiClient.StripCodeFences(json));
        var list = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
            : doc.RootElement.TryGetProperty("topics", out var t) && t.ValueKind == JsonValueKind.Array ? t
            : throw new InvalidDataException("la respuesta no trae \"topics\"");
        static List<string> Strings(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).Distinct().ToList() : [];
        var result = new List<VideoTopic>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Int(item, "from") is not { } from || Int(item, "to") is not { } to) continue;
            from = Math.Max(from, result.Count > 0 ? result[^1].To + 1 : 1);
            to = Math.Min(to, scenes);
            if (to < from) continue;
            var sources = Strings(item, "sources").Select(id => catalog.Sources.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Id)
                .OfType<string>().Where(id => catalog.Usable.Any(s => s.Source == id)).ToList();
            result.Add(new VideoTopic
            {
                From = from, To = to, About = Str(item, "about") ?? "", Sources = sources,
                Characters = Strings(item, "characters").Select(catalog.CastName).ToList(),
                Story = sources.Count > 0 && item.TryGetProperty("story", out var st) && st.ValueKind == JsonValueKind.True,
            });
        }
        return result.Count > 0 ? result : throw new InvalidDataException("ningún tema válido");
    }

    /// <summary>Respuesta de la reserva → planos por escena, sin repetidos ni inexistentes. Público para tests.</summary>
    public static Dictionary<int, List<string>> ParseReserved(string json, SeriesCatalog catalog, int scenes)
    {
        var result = new Dictionary<int, List<string>>();
        var moments = new HashSet<int>();
        using var doc = JsonDocument.Parse(GeminiClient.StripCodeFences(json));
        var list = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
            : doc.RootElement.TryGetProperty("scenes", out var s) && s.ValueKind == JsonValueKind.Array ? s
            : throw new InvalidDataException("la reserva no trae \"scenes\"");
        foreach (var scene in list.EnumerateArray())
        {
            if (scene.ValueKind != JsonValueKind.Object || Int(scene, "n") is not { } n || n < 1 || n > scenes
                || !scene.TryGetProperty("ids", out var ids) || ids.ValueKind != JsonValueKind.Array) continue;
            foreach (var id in ids.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => PlanoId(i.GetString()!)).Take(3))
                if (catalog.Find(id) is { Desc: not null, Usable: not false } shot && moments.Add(shot.Moment))
                {
                    if (!result.TryGetValue(n, out var mine)) result[n] = mine = [];
                    mine.Add(shot.Id);
                }
        }
        return result;
    }

    private const string System = """
        Sos el director de montaje de un canal de YouTube sobre anime. Elegís qué se ve en cada frase de la narración
        para que la imagen MUESTRE lo que se está diciendo: el personaje del que se habla haciendo lo que se cuenta, el
        lugar, el momento, la emoción. Trabajás solo con el catálogo de planos que te dan. Respondés solo JSON.
        """;

    /// <summary>El pedido de un tramo de escenas. Público para tests.</summary>
    public static string Prompt(VideoPlan plan, SeriesCatalog catalog, string catalogText, int from, int to,
        IReadOnlyCollection<string> presented, IReadOnlyDictionary<int, List<string>>? reserved = null)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"""
            Serie: {catalog.Series}. Video: «{plan.Title}».

            CATÁLOGO: planos de los videos oficiales. Cada línea: id [duración] {"{"}personajes{"}"} qué se ve | lugar | tono | texto en pantalla.

            {catalogText}

            REGLAS
            1. Cada escena es una lista de tomas en orden. Cada toma: "at" = de 1 a 4 palabras copiadas TAL CUAL de esa
               escena, donde empieza la toma (la primera toma empieza con las primeras palabras); "show" = qué se ve.
            2. Ritmo rápido: un corte cada 5 a 8 palabras (unos 2 segundos). Nunca más de 10 palabras sin cortar.
            3. "show" puede ser:
               - "plano:<id>" — LO NORMAL, casi siempre. Un plano del catálogo que muestre lo que dice ESA frase. Si se habla de un personaje, un
                 plano donde aparece haciendo algo que tenga que ver; si se habla de un lugar o una acción, ese lugar o
                 esa acción; si es una emoción, un plano con ese tono. Preferí los planos del video del que se está
                 hablando (la temporada, el videoclip). Agregá "alt": otros 3 ids que también sirvan, de mejor a peor.
               - "character: Nombre" — el retrato oficial. Solo la primera vez que se presenta a un personaje, o si
                 ningún plano lo muestra.
               - "poster: Título" — el póster de una serie o temporada cuando se la nombra.
               - "card: Título | subtítulo" — en español, un DATO duro: fecha, cifra, premio, nombre de un tema musical. Sale
                 animado encima de un plano. Como mucho uno cada 8 escenas. Nunca una frase suelta ni una muletilla.
               - "gap: lo que habría que ver" — solo si NINGÚN plano tiene relación con la frase. Igual agregá "alt" con
                 los 3 planos más cercanos por tono o tema: se usa uno de esos.
            4. Respetá el TEMA de cada tramo, pero si una frase nombra el videojuego, mostrá el videojuego, y si nombra a
               alguien del equipo, el detrás de escena: aunque un plano de otra temporada tenga un tono parecido, no va.
            5. Ningún plano se repite en todo el video (si uno de una historia ya contada sigue en el catálogo, podés
               volver a él cuando la frase recuerda ESE momento u objeto). Los ids tienen que existir en el catálogo.

            """);
        if (presented.Count > 0) sb.Append("Personajes ya presentados con su retrato: ").Append(string.Join(", ", presented.Distinct())).Append("\n");
        sb.Append(CultureInfo.InvariantCulture, $"\nGUION (escenas {from + 1} a {to} de {plan.Scenes.Count}):\n\n");
        VideoTopic? topic = null;
        for (var i = from; i < to; i++)
        {
            if ((plan.Topics ?? []).FirstOrDefault(t => i + 1 >= t.From && i + 1 <= t.To) is { } current && current != topic)
            {
                topic = current;
                sb.Append(CultureInfo.InvariantCulture, $"--- TEMA: {topic.About}. Planos SOLO de: {string.Join(", ", topic.Sources)}");
                if (topic.Characters.Count > 0) sb.Append(" (o donde aparezca ").Append(string.Join(", ", topic.Characters)).Append(')');
                sb.Append(topic.Story ? ". SE CUENTA UNA HISTORIA: UNA sola toma por escena (dos si pasa de 14 palabras), en el orden del video, sin retratos ni pósters ---\n" : " ---\n");
            }
            sb.Append(CultureInfo.InvariantCulture, $"[{i + 1}] {plan.Scenes[i].Narration}\n");
            if (reserved?.GetValueOrDefault(i + 1) is { Count: > 0 } mine)
                sb.Append("    planos reservados para esta escena (usalos acá, donde se dice lo que muestran): ").Append(string.Join(", ", mine)).Append('\n');
            // Lo que ya marcaron el storyboard y el detector de menciones (pósters, tarjetas, retratos): pistas.
            var hints = (plan.Scenes[i].Shots ?? []).Select(s => s.Show).Where(s => !s.StartsWith("scene:", StringComparison.OrdinalIgnoreCase)
                && !s.StartsWith("plano:", StringComparison.OrdinalIgnoreCase)).ToList();
            if (hints.Count > 0) sb.Append("    pistas: ").Append(string.Join(" · ", hints)).Append('\n');
        }
        sb.Append($$"""

            Formato: {"scenes":[{"n":{{from + 1}},"shots":[{"at":"…","show":"plano:…","alt":["…","…","…"]},{"at":"…","show":"card: …","alt":[]}]}, …]}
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
                var alternatives = shot.TryGetProperty("alt", out var alt) && alt.ValueKind == JsonValueKind.Array
                    ? alt.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => PlanoId(a.GetString()!)).ToList()
                    : null;
                list.Add(new DirectorShot(at.Trim(), show.Trim(), Str(shot, "card")?.Trim() is { Length: > 0 } c ? c : null,
                    alternatives is { Count: > 0 } ? alternatives : null));
            }
            result[n.Value] = list;
        }
        return result;
    }

    private static string PlanoId(string s) =>
        s.Trim() is var t && t.StartsWith("plano:", StringComparison.OrdinalIgnoreCase) ? t[6..].Trim() : t;

    /// <summary>
    /// La frase nombra a uno o más personajes y el plano muestra SOLO a otros: se habla
    /// de King y se ve a David. Público para tests.
    /// </summary>
    public static bool ShowsSomeoneElse(string narration, CatalogShot shot, SeriesCatalog catalog)
    {
        if (shot.Chars.Count == 0) return false;
        var named = Named(narration, catalog);
        return named.Count > 0 && !shot.Chars.Any(c => named.Any(n => VideoRenderService.SameCharacter(n, c)));
    }

    /// <summary>Personajes del elenco que la frase nombra (por su nombre o un apodo). Público para tests.</summary>
    public static List<string> Named(string narration, SeriesCatalog catalog)
    {
        var tokens = ShotTiming.Tokens(narration);
        return catalog.Cast.Where(c => (c.Aliases ?? []).Append(c.Name).SelectMany(ShotTiming.Tokens).Any(t => t.Length > 2 && tokens.Contains(t)))
            .Select(c => c.Name).ToList();
    }

    /// <summary>
    /// Cuánto tiene que ver un plano con una frase: palabras en común (por raíz) con su
    /// descripción, lugar y tono, y el doble si muestra a un personaje nombrado. Sin IA:
    /// decide los rellenos y los reemplazos de planos repetidos. Público para tests.
    /// </summary>
    public static double Relevance(string narration, CatalogShot shot)
    {
        static HashSet<string> Stems(string text) => ShotTiming.Tokens(text).Where(t => t.Length > 3).Select(t => t.Length > 5 ? t[..5] : t).ToHashSet();
        var said = Stems(narration);
        var shown = Stems($"{shot.Desc} {shot.Place} {shot.Mood}");
        var score = said.Count(shown.Contains) * 1.0;
        var tokens = ShotTiming.Tokens(narration);
        foreach (var c in shot.Chars)
            if (ShotTiming.Tokens(c).Any(t => t.Length > 2 && tokens.Contains(t))) score += 2;
        return score;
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
    public static DirectorOutcome Apply(VideoPlan plan, IReadOnlyDictionary<int, List<DirectorShot>> proposal, SeriesCatalog catalog,
        IReadOnlyDictionary<int, List<string>>? reserved = null)
    {
        var owner = (reserved ?? new Dictionary<int, List<string>>()).SelectMany(r => r.Value.Select(id => (id, r.Key)))
            .ToDictionary(x => x.id, x => x.Key, StringComparer.OrdinalIgnoreCase);
        var focus = new ShotFocus(plan, catalog, reserved);
        CatalogShot? last = null; // último plano elegido: en una historia, se sigue desde ahí
        var lastCard = -100;
        var issues = new List<DirectorIssue>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedMoments = new HashSet<int>();
        var returned = new HashSet<int>();
        var shownAt = new Dictionary<int, int>(); // momento → escena donde salió
        var presented = new List<string>();
        int planos = 0, gaps = 0, total = 0, at = 0; // at: escena que se está armando (0..n-1)

        // Vuelve una sola vez y no enseguida: dos veces seguidas se lee como un error.
        bool MayReturn(CatalogShot s, int scene) => focus.CanReturn(scene, s) && !returned.Contains(s.Moment)
            && scene - shownAt.GetValueOrDefault(s.Moment, -100) >= MinScenesBeforeReturn;

        bool TryTake(CatalogShot shot)
        {
            if (usedIds.Contains(shot.Id) || usedMoments.Contains(shot.Moment))
            {
                if (!MayReturn(shot, at) || !returned.Add(shot.Moment)) return false;
            }
            usedIds.Add(shot.Id);
            usedMoments.Add(shot.Moment);
            last = shot;
            shownAt[shot.Moment] = at;
            return true;
        }

        // Libre para una escena: sin usar y no reservado para otra.
        bool Free(CatalogShot s, int scene) => s.Desc is not null && s.Usable != false
            && (!usedIds.Contains(s.Id) && !usedMoments.Contains(s.Moment) || MayReturn(s, scene - 1)) && (!owner.TryGetValue(s.Id, out var n) || n == scene);

        // El mejor plano libre para una escena (0..n-1). Con tema alcanza con que sea del tema;
        // sin tema tiene que tener que ver con la frase (minScore).
        CatalogShot? Best(int i, double minScore) => catalog.Usable.Where(s => Free(s, i + 1))
            .Select(s => (Shot: s, Score: focus.Score(i, s, last) + (owner.GetValueOrDefault(s.Id) == i + 1 ? 100 : 0)))
            .Where(x => focus.TopicOf(i) is null ? x.Score >= minScore : x.Score > -100 * ShotFocus.SameWorld + 1)
            .OrderByDescending(x => x.Score).Select(x => x.Shot).FirstOrDefault();

        for (var i = 0; i < plan.Scenes.Count; i++)
        {
            var scene = plan.Scenes[i];
            var words = ShotTiming.Tokens(scene.Narration);
            at = i;
            var result = new List<VideoShotSpec>();
            var fromWord = 0;
            foreach (var proposed in proposal.GetValueOrDefault(i + 1) ?? [])
            {
                var p = proposed;
                void Drop(string why) => issues.Add(new DirectorIssue(i + 1, p.At, p.Show, why));

                var anchor = p.At;
                // Después de la primera, cada toma tiene que empezar DESPUÉS de la anterior.
                var word = FindWords(words, ShotTiming.Tokens(p.At), result.Count == 0 ? 0 : fromWord + 1);
                if (word is null)
                {
                    if (result.Count > 0) { Drop("«at» no está en la narración después de la toma anterior: descartada"); continue; }
                    anchor = FirstWords(scene.Narration);
                    issues.Add(new DirectorIssue(i + 1, p.At, p.Show, $"«at» no está en la narración: arranca con la escena («{anchor}»)"));
                    word = 0;
                }
                // Una historia respira: menos de 8 palabras (2,5 s) no alcanzan para ver lo que pasa.
                if (focus.IsStory(i) && result.Count > 0 && (word.Value - fromWord < StoryWordsPerShot || words.Count - word.Value < StoryWordsPerShot))
                {
                    Drop("la historia va con planos más largos: descartada");
                    continue;
                }

                VideoShotSpec? spec = null;
                var show = p.Show.Trim();
                // El plano pedido no está libre (repetido, inexistente) o es un hueco: la
                // primera alternativa que sirva, y si no, el plano libre que más tiene que ver.
                var wanted = show.StartsWith("plano:", StringComparison.OrdinalIgnoreCase) ? PlanoId(show) : null;
                var gap = show.StartsWith("gap:", StringComparison.OrdinalIgnoreCase);
                // Un dato cada tanto: con tarjetas seguidas el video vuelve a ser de texto.
                var card = show.StartsWith("card:", StringComparison.OrdinalIgnoreCase) && i - lastCard < MinScenesBetweenCards;
                if ((wanted is not null && (catalog.Find(wanted) is not { } w || !Free(w, i + 1) || !focus.Accepts(i, w))) || gap || card)
                {
                    var number = i;
                    var other = (p.Alternatives ?? []).Select(catalog.Find).FirstOrDefault(s => s is not null && Free(s, number + 1) && focus.Accepts(number, s))
                        ?? Best(number, 2);
                    if (other is not null)
                    {
                        issues.Add(new DirectorIssue(i + 1, p.At, p.Show, $"va {other.Id} en su lugar"));
                        show = $"plano: {other.Id}";
                    }
                }
                if (show.StartsWith("plano:", StringComparison.OrdinalIgnoreCase))
                {
                    var id = show[6..].Trim();
                    var shot = catalog.Find(id);
                    if (shot is null) { Drop($"el plano «{id}» no existe en el catálogo"); continue; }
                    if (shot.Desc is null || shot.Usable == false) { Drop($"el plano «{id}» no es usable"); continue; }
                    if (!TryTake(shot)) { Drop($"el plano «{id}» ya se usó (o el mismo momento en otra fuente)"); continue; }
                    spec = new VideoShotSpec { At = anchor, Show = $"plano: {shot.Id}" };
                    planos++;
                }
                else if (show.StartsWith("gap:", StringComparison.OrdinalIgnoreCase))
                {
                    spec = Gap(anchor, show[4..].Trim(), p.Card);
                }
                else
                {
                    var r = ShotReference.Parse(show);
                    if (r.Kind == ShotKind.Scene)
                        spec = Gap(anchor, r.Value, p.Card);
                    else if (r.Kind == ShotKind.Character && r.Names.Count > 0
                             && r.Names.All(n => presented.Any(x => VideoRenderService.SameCharacter(x, n))))
                    {
                        // Ya presentado: un plano donde aparece, sin usar.
                        var name = r.Names[0];
                        var number = i;
                        var appears = catalog.Usable.Where(s => s.Chars.Any(c => VideoRenderService.SameCharacter(c, name)) && Free(s, number + 1))
                            .OrderByDescending(s => focus.Score(number, s, last)).FirstOrDefault(s => focus.Rank(number, s) < ShotFocus.Off);
                        if (appears is not null && TryTake(appears))
                        {
                            spec = new VideoShotSpec { At = anchor, Show = $"plano: {appears.Id}" };
                            planos++;
                            issues.Add(new DirectorIssue(i + 1, p.At, p.Show, $"{name} ya presentado: va el plano {appears.Id} donde aparece"));
                        }
                        else spec = new VideoShotSpec { At = anchor, Show = show };
                    }
                    else
                    {
                        if (r.Kind == ShotKind.Character) presented.AddRange(r.Names);
                        spec = new VideoShotSpec { At = anchor, Show = show };
                    }
                }
                if (spec.Show.StartsWith("card:", StringComparison.OrdinalIgnoreCase)) lastCard = i;
                if (spec.Gap is not null) gaps++;
                result.Add(spec);
                fromWord = word.Value;
            }
            if (result.Count == 0 && Best(i, 1) is { } rescue && TryTake(rescue))
            {
                result.Add(new VideoShotSpec { At = FirstWords(scene.Narration), Show = $"plano: {rescue.Id}" });
                issues.Add(new DirectorIssue(i + 1, "", "", $"sin tomas del director: va {rescue.Id}"));
                planos++;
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

    /// <summary>
    /// Vuelve a pasar por <see cref="Apply"/> las tomas que ya trae el plan (editado a
    /// mano, o de antes de una regla nueva o de un cambio del catálogo). No usa IA.
    /// </summary>
    public static DirectorOutcome Revalidate(VideoPlan plan, SeriesCatalog catalog)
    {
        if (!plan.ShotsReviewed) return Apply(plan, Current(plan), catalog);
        var planos = 0;
        foreach (var (scene, i) in plan.Scenes.Select((s, i) => (s, i)))
        {
            var words = ShotTiming.Tokens(scene.Narration);
            var from = 0;
            foreach (var shot in scene.Shots ?? [])
            {
                from = FindWords(words, ShotTiming.Tokens(shot.At), from)
                    ?? throw new InvalidOperationException($"Escena {i + 1}: «{shot.At}» no está en la narración, en orden");
                var r = ShotReference.Parse(shot.Show);
                if (r.Kind != ShotKind.Plano) continue;
                if (catalog.Find(r.Value) is not { Desc: not null } found || found.Usable == false)
                    throw new InvalidOperationException($"Escena {i + 1}: el plano «{r.Value}» no existe o no es usable");
                planos++;
            }
        }
        return new DirectorOutcome([], plan.Scenes.Sum(s => s.Shots?.Count ?? 0), planos, 0);
    }

    /// <summary>Las tomas que ya trae el plan, como si las propusiera el director.</summary>
    private static Dictionary<int, List<DirectorShot>> Current(VideoPlan plan) =>
        plan.Scenes.Select((s, i) => (Number: i + 1, Shots: (s.Shots ?? [])
                .Select(x => new DirectorShot(x.At, x.Show == "keyart" && x.Gap is not null ? "gap: " + x.Gap : x.Show)).ToList()))
            .ToDictionary(x => x.Number, x => x.Shots);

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
