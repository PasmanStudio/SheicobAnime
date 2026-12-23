using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AnimeIndex.Api.Data.Entities;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.AiRewrite;

/// <summary>
/// Turns a raw scraped news item into finished, original <see cref="NewsContent"/>.
///
/// Primary path: Gemini rewrites the article in SheicobAnime's own voice (voseo rioplatense,
/// editorial, never copying or crediting the source) and returns structured JSON.
///
/// Fallback path (no API key, or any failure): a clean heuristic builds presentable content
/// from the (already chrome-stripped) summary so the post still goes out — just less polished.
/// </summary>
public class NewsRewriteService(
    AiSettings settings,
    GeminiClient gemini,
    ILogger<NewsRewriteService> logger)
{
    private const string SystemInstruction =
        """
        Sos el editor de SheicobAnime, un sitio de noticias de anime, manga y cultura otaku para toda Latinoamérica.
        Reescribís noticias con voz propia para Instagram. Reglas estrictas:
        - Escribí en español latinoamericano neutro y cercano, entendible en toda Latinoamérica. Tono entusiasta pero claro y editorial, sentence case. EVITÁ modismos muy locales o argentinos (nada de "che", "posta", "un golazo", "armar una banda", "re", "boludo", "pibe").
        - El texto debe ser ORIGINAL, redactado de cero. NUNCA copies frases de la fuente.
        - NUNCA menciones ni acredites a la fuente original, otros sitios, ni textos como "todos los derechos reservados", menús, "publicado por" o nombres de autores ajenos.
        - No inventes datos: si no estás seguro de un dato, no lo afirmes.
        - Nada de clickbait barato ni MAYÚSCULAS sostenidas. Sé claro y atractivo.
        - El caption va sin hashtags y sin el @ de la cuenta (eso se agrega aparte).
        Devolvé EXCLUSIVAMENTE un objeto JSON válido, sin texto adicional ni ```.
        """;

    public async Task<NewsContent> RewriteAsync(AnimeNewsItem item, CancellationToken ct = default)
    {
        if (!settings.IsConfigured)
            return BuildHeuristic(item);

        try
        {
            var prompt = BuildUserPrompt(item);
            var result = OfficialChannels.IsOfficialSource(item.SourceKey)
                ? await GenerateForOfficialAsync(prompt, ct)
                : await gemini.GenerateDetailedAsync(SystemInstruction, prompt, settings.UseWebSearch, ct: ct);
            var dto    = ParseJson(result.Text);

            var content = ToContent(dto, item);
            if (content is not null)
            {
                // Modelo y grounding REALES, no los configurados: hasta sep-2026
                // esta línea imprimía settings.Model y websearch=true mientras
                // todos los rewrites corrían en Gemma sin grounding.
                logger.LogInformation(
                    "AiRewrite: rewrote [{Source}] \"{Title}\" via {Model} (websearch={Ws})",
                    item.SourceKey, Truncate(item.Title, 50), result.Model, result.Grounded);
                return content;
            }

            logger.LogWarning("AiRewrite: model output unusable for \"{Title}\" — using heuristic",
                Truncate(item.Title, 50));
        }
        // Solo re-lanza si el CALLER canceló. El timeout de Gemini (HttpClient)
        // llega como TaskCanceledException con token interno cancelado — se traga
        // y cae al heurístico (si no, tumbaba TODO el news pipeline por un timeout).
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AiRewrite: rewrite failed for \"{Title}\" — using heuristic",
                Truncate(item.Title, 50));
        }

        return BuildHeuristic(item);
    }

    /// <summary>
    /// Un anuncio oficial no tiene texto de respaldo en español: si la IA falla no
    /// se publica. En las pruebas del 23-dic-2026, 2 de 9 llamadas se colgaron hasta
    /// el timeout y las demás respondieron en segundos; por eso la espera es corta
    /// y hay un reintento. Sin búsqueda web: solo vale lo que dice el canal.
    /// </summary>
    private async Task<GeminiResult> GenerateForOfficialAsync(string prompt, CancellationToken ct)
    {
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(30));
            return await gemini.GenerateDetailedAsync(SystemInstruction, prompt, useWebSearch: false, ct: attempt.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("AiRewrite: falló la traducción ({Error}) — segundo intento", ex.GetType().Name);
            return await gemini.GenerateDetailedAsync(SystemInstruction, prompt, useWebSearch: false, ct: ct);
        }
    }

    // ── Prompt ─────────────────────────────────────────────────────────────────

    private static string BuildUserPrompt(AnimeNewsItem item)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Reescribí esta noticia de anime/manga para un post de Instagram de SheicobAnime.");
        var official = OfficialChannels.IsOfficialSource(item.SourceKey);
        if (!official)
            sb.AppendLine("Si la información es escasa, podés complementarla con contexto público confiable sobre el mismo tema.");
        sb.AppendLine("Las slides del posteo muestran el titular + key_points (frases cortas). El caption es TEXTO APARTE:");
        sb.AppendLine();
        sb.AppendLine($"Título de referencia: {item.Title}");
        if (!string.IsNullOrWhiteSpace(item.Summary))
        {
            sb.AppendLine("Contenido de referencia (resumilo y reescribilo, no lo copies):");
            sb.AppendLine(item.Summary);
        }
        if (official)
        {
            sb.AppendLine();
            sb.AppendLine("OJO: el material es el título y la descripción que publicó el canal oficial japonés junto al video. "
                        + "Escribí TODO en español, sin un solo carácter japonés en ningún campo, hashtags incluidos.");
            // En la prueba del 23-dic-2026 el resumen de Jujutsu Kaisen 4 hablaba del
            // "arco del Incidente" y el tráiler es del Culling Game: un título solo
            // es poco material y el modelo rellenaba de memoria.
            sb.AppendLine("- Contá SOLO lo que dice ese material: obra, qué se anuncia, fecha, formato, estudio. "
                        + "La premisa podés contarla si está escrita ahí. PROHIBIDO agregar de memoria arcos, trama, personajes, entregas anteriores o qué se ve en el video. "
                        + "Si el material es corto, el caption también: 1 o 2 párrafos alcanzan, y key_points puede traer solo 1 o 2 ideas. "
                        + "Los nombres de arcos o subtítulos van tal cual aparecen.");
            sb.AppendLine("- Nombrá la obra como se la conoce en Latinoamérica (Haikyu!!, Los diarios de la boticaria) y, si no estás "
                        + "seguro de ese nombre, con su título oficial en inglés o en romaji. No inventes una traducción.");
            sb.AppendLine("- NO nombres personas (staff, elenco, cantantes) que en el material estén en kanji: su lectura no se puede deducir. "
                        + "Podés nombrar las que ya aparecen en alfabeto latino, y los estudios conocidos.");
            sb.AppendLine("- Convertí las fechas japonesas (2027年6月4日 = 4 de junio de 2027). Son de Japón: decilo en el caption.");
            sb.AppendLine("- Ignorá los enlaces, los avisos legales y las redes de la descripción. \"donde\" solo si es una plataforma "
                        + "internacional o 'cines de Japón'; un canal de TV japonés no va.");
        }
        sb.AppendLine();
        sb.AppendLine("Devolvé un JSON con exactamente estas claves:");
        sb.AppendLine("""
            {
              "hook": "El título del video, en tipografía gigante: OBRA + QUÉ PASÓ, y la fecha o el número si es lo importante. De 3 a 7 palabras, máx 36 caracteres. Tiene que entenderse solo: si el material trae la fecha, usala en vez de 'pronto' o 'próximamente'; nunca solo el nombre de la obra ni un verbo sin decir qué ('Dandadan confirma' está MAL, 'Dandadan vuelve en julio de 2027' está BIEN). Sin punto final. Escribilo normal: el renderer lo pasa a mayúsculas. Ej: 'Free Fire x anime: ya hay fecha', 'Murió el creador de Berserk'.",
              "tipo": "una de estas, la que mejor describa la noticia: TRÁILER, ESTRENO, PELÍCULA, TEMPORADA, ANUNCIO, MÚSICA, MANGA, LIVE ACTION, VIDEOJUEGO, DOBLAJE.",
              "datos": [{"etiqueta": "máx 18 caracteres: CUÁNDO, QUÉ ANUNCIARON, DÓNDE VERLO, DE QUÉ TRATA, BASADO EN, OPENING, ESTUDIO, DOBLAJE, EPISODIOS…", "dato": "el dato, máx 28 caracteres: 'Temporada 3', 'Julio de 2027', 'Science SARU'", "detalle": "otro dato que lo completa, máx 48 caracteres, o null"}],
              "cuando": "CUÁNDO pasa lo que anuncia la noticia, corto y en español: '1 de julio 2026', 'enero 2027', 'otoño 2026', 'ya disponible', '20 de noviembre'. SOLO si la fecha aparece en el material de referencia. Si no aparece, null. NO la deduzcas, NO la estimes, NO uses tu conocimiento previo para completarla: una fecha equivocada es peor que ninguna.",
              "donde": "DÓNDE se va a poder ver, corto: 'Crunchyroll', 'Netflix', 'cines de Japón', 'Disney+'. Misma regla que cuando: SOLO si está en el material de referencia, si no null.",
              "resumen": "UNA frase COMPLETA de máximo 90 caracteres que se muestra sobre el video, debajo de la fecha. Tiene que entenderse sola, sin haber leído nada más, y cerrar con punto. Contá QUÉ pasó, no repitas el hook. Si no te entra en 90 caracteres, acortá la idea — NO la cortes por la mitad. Ej: 'MAPPA confirmó la cuarta temporada para el invierno de 2027.'",
              "headline": "titular original, atractivo, máx ~80 caracteres. Frase completa, SIN puntos suspensivos.",
              "lede": "una sola frase que amplíe el titular, máx ~110 caracteres. Completa, SIN puntos suspensivos.",
              "key_points": ["3 a 5 ideas cortas, autoconclusivas y bien distintas entre sí, máx ~95 caracteres cada una. Cada una es una frase COMPLETA, sin '...' ni recortes. Van en las slides."],
              "caption": "la descripción de la publicación, máx 700 caracteres. PRIMERA FRASE: la noticia completa —obra, qué pasó y fecha si está— en máx 120 caracteres; es lo único que se lee sin tocar 'más'. Después 1 o 2 párrafos cortos con datos concretos del material que no estén en la primera frase; si no hay más datos, no lo alargues ni supongas quién participa. ÚLTIMA LÍNEA: una sola pregunta concreta sobre ESTA noticia, que nombre algo de la obra y que un fan pueda contestar (nada de '¿qué opinás?' ni '¿qué esperás ver?'). PROHIBIDO abrir con 'La espera', 'Atención', 'Los fans de', 'Prepárense' o 'Grandes noticias'. PROHIBIDO pedir que etiqueten, compartan, guarden o comenten una palabra. Separá los párrafos con un salto de línea (\\n). Sin hashtags. Sin @.",
              "hashtags": ["2 o 3 hashtags SIN el símbolo #, en minúscula y sin espacios: la obra y lo más específico de la noticia"]
            }
            """);
        sb.AppendLine();
        sb.AppendLine("SOBRE \"datos\": son tarjetas que van apareciendo durante el video y son lo que nosotros le SUMAMOS al tráiler. "
                    + "De 3 a 6, cada una con información distinta, de la más importante a la menos. No describas lo que se ve en el video "
                    + "ni repitas el hook. Buscá en TODO el material: premisa de la historia, obra original y su autor si está en alfabeto latino, "
                    + "canción y artista, estudio, día de emisión, plataformas. SOLO datos que estén ahí: con 2 buenos alcanza. "
                    + "PROHIBIDO el relleno: nada de 'anunciado oficialmente', 'el estudio continúa a cargo', 'gran expectativa' ni frases "
                    + "que servirían para cualquier anime. Si el detalle no agrega un dato nuevo, null.");
        sb.AppendLine();
        // "cuando"/"donde" se renderizan como una línea propia sobre el video
        // ("1 DE JULIO 2026 • CRUNCHYROLL"), así que un dato equivocado queda
        // quemado en el reel a la vista de todos. Por eso se insiste acá además
        // del schema: los modelos completan fechas plausibles con demasiada
        // facilidad, y para esto preferimos el hueco antes que el invento.
        sb.AppendLine("SOBRE \"cuando\" y \"donde\": se muestran QUEMADOS sobre el video, así que un dato "
                    + "equivocado queda a la vista de todos. Extraelos del material de referencia y nada más. "
                    + "Si el material no dice la fecha o la plataforma, poné null. Preferimos el hueco al invento.");
        return sb.ToString();
    }

    // ── JSON parsing (tolerant: model may wrap in prose or ``` fences) ───────────

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static RewriteDto? ParseJson(string raw)
    {
        var slice = GeminiClient.ExtractJsonObject(raw);
        if (!slice.StartsWith('{')) return null;

        try { return JsonSerializer.Deserialize<RewriteDto>(slice, JsonOpts); }
        catch { return null; }
    }

    private static NewsContent? ToContent(RewriteDto? dto, AnimeNewsItem item)
    {
        if (dto is null) return null;

        var headline = Clean(dto.Headline);
        var caption  = Clean(dto.Caption);
        if (string.IsNullOrWhiteSpace(headline) || string.IsNullOrWhiteSpace(caption))
            return null;

        var material = $"{item.Title}\n{item.Summary}";

        var keyPoints = (dto.KeyPoints ?? [])
            .Select(Clean)
            .Where(p => !string.IsNullOrWhiteSpace(p) && p!.Length >= 15)
            .Select(p => p!)
            .Take(5)
            .ToList();

        var hashtags = (dto.Hashtags ?? [])
            .Select(h => Clean(h)?.TrimStart('#').Replace(" ", "").Replace("#", "").ToLowerInvariant())
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h!)
            .Distinct()
            .Take(10)
            .ToList();

        return new NewsContent(headline!, Clean(dto.Lede), keyPoints, caption!, hashtags,
            FromAi: true,
            // Un gancho con un número o un mes que no está en el material se
            // descarta: lo reemplaza el titular (ver HookTextFor).
            Hook: Clean(dto.Hook) is { } hook && NewsFacts.IsGrounded(hook, material) ? hook : null,
            // Se capan cortos: son una línea sobre el video, no una frase. Un
            // modelo que devuelve "a partir del 1 de julio de 2026 en exclusiva
            // por Crunchyroll" en `cuando` se descarta en vez de romper el layout.
            Cuando: ShortMeta(dto.Cuando, 24) is { } cuando && NewsFacts.IsGrounded(cuando, material) ? cuando : null,
            Donde: ShortMeta(dto.Donde, 22),
            // 90 es el presupuesto real del renderer: más que eso no entra en 2
            // líneas sobre el video. Si el modelo se pasa se descarta entero —
            // recortarlo acá nos devolvería el mismo texto cortado que este
            // campo vino a evitar.
            Resumen: ShortMeta(dto.Resumen, 90),
            Tipo: NewsFacts.TypeOrDefault(dto.Tipo),
            Datos: NewsFacts.Clean(
                dto.Datos?.Select(d => new NewsFact(d.Etiqueta ?? "", d.Dato ?? "", d.Detalle)), material));
    }

    // ── Heuristic fallback (clean, but not a true rewrite) ───────────────────────

    private static NewsContent BuildHeuristic(AnimeNewsItem item)
    {
        var paragraphs = (item.Summary ?? string.Empty)
            .Split(["\n\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToList();

        var lede = paragraphs.Count > 0 ? FirstSentence(paragraphs[0], 120) : null;

        var keyPoints = new List<string>();
        for (var i = 1; i < paragraphs.Count && keyPoints.Count < 2; i++)
        {
            var s = FirstSentence(paragraphs[i], 110);
            if (!string.IsNullOrWhiteSpace(s) && s!.Length >= 20) keyPoints.Add(s!);
        }

        // Caption = el cuerpo de la noticia, lo más completo que dé el artículo.
        //
        // Antes arrancaba en el párrafo 3 para "no repetir lo que ya se ve en las
        // slides", y eso lo dejaba anémico: con un artículo de 3 párrafos el
        // caption terminaba siendo SOLO el lede. Además desde sep-2026 el reel de
        // tráiler ya no lleva slides de puntos clave (maxKeyPoints: 0), así que
        // esos párrafos no se muestran en ningún lado — saltearlos era tirar la
        // única información que teníamos. Caso real: "Witch on the Holy Night"
        // (10-sep-2026), donde Gemini bloqueó el rewrite por un falso positivo de
        // seguridad y el post salió con dos renglones.
        //
        // Se recorre TODO el artículo desde el párrafo 1 y se corta por
        // presupuesto de caracteres, no por índice.
        var caption = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(lede)) caption.Append(lede);
        for (var i = 1; i < paragraphs.Count && caption.Length < 1200; i++)
        {
            var s = FirstSentence(paragraphs[i], 220);
            if (string.IsNullOrWhiteSpace(s) || s!.Length < 25) continue;
            // Sin repetir el lede ni una frase ya incluida
            if (caption.ToString().Contains(s!, StringComparison.OrdinalIgnoreCase)) continue;
            if (caption.Length > 0 && caption[^1] is not ('.' or '!' or '?')) caption.Append('.');
            caption.Append("\n\n").Append(s);
        }
        if (caption.Length > 0 && caption[^1] is not ('.' or '!' or '?')) caption.Append('.');

        // Cierre SIN promesa falsa. "Te lo contamos completo en SheicobAnime"
        // prometía una nota que no existe: el sitio es un índice de series, no un
        // medio, y el artículo original es de la fuente —que por regla no
        // acreditamos—. Quien tocaba "link en la bio" buscando la nota completa
        // no encontraba nada. Ahora se cierra invitando a comentar, que es lo que
        // sí podemos cumplir y además es señal de ranking.
        caption.Append("\n\n¿Qué opinás? Contanos en los comentarios 👇");

        // El resumen del video tiene que entrar COMPLETO o no ir. Sin IA no hay
        // quien redacte una frase de 90 caracteres, así que se busca la primera
        // oración del artículo que YA entre en el presupuesto; si ninguna entra,
        // queda null y el renderer no dibuja nada. Recortar acá reintroduciría
        // el "…" que este campo vino a sacar.
        var resumen = paragraphs
            .Select(p => FirstSentence(p, 400))
            .FirstOrDefault(s => s is { Length: >= 25 and <= 90 } && !s.EndsWith('…'));

        return new NewsContent(item.Title.Trim(), lede, keyPoints, caption.ToString(), [],
            FromAi: false, Resumen: resumen);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Un dato de meta ("cuando"/"donde") solo sirve si es CORTO: va en una línea
    /// sobre el video junto al otro. Más largo que el cap se descarta entero en
    /// vez de romper el layout o salir recortado a la mitad. También se filtran
    /// los "null"/"n/a" que los modelos devuelven como texto en vez de como null.
    /// Público estático para tests.
    /// </summary>
    public static string? ShortMeta(string? raw, int maxLen)
    {
        var s = Clean(raw)?.TrimEnd('.', ',', ';');
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (NullishText.Contains(s)) return null;
        return s.Length <= maxLen ? s : null;
    }

    private static readonly HashSet<string> NullishText =
        new(StringComparer.OrdinalIgnoreCase)
        { "null", "none", "n/a", "na", "-", "?", "desconocido", "sin fecha", "no especificado", "no especificada" };

    private static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim().Trim('"').Trim();
        // Drop trailing ellipsis the model sometimes adds — slides auto-fit, so nothing is cut.
        while (true)
        {
            if (t.EndsWith('…')) t = t[..^1].TrimEnd();
            else if (t.EndsWith("...")) t = t[..^3].TrimEnd();
            else break;
        }
        return t.Length == 0 ? null : t;
    }

    private static string? FirstSentence(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();

        // Skip a tiny leading fragment ("ADS.", "PUBLICIDAD.", "Foto:") before the real sentence.
        var firstBreak = t.IndexOfAny(['.', '!', '?', ':']);
        if (firstBreak is > 0 and < 12 && firstBreak + 1 < t.Length)
            t = t[(firstBreak + 1)..].TrimStart();

        var end = t.IndexOfAny(['.', '!', '?']);
        var s   = end > 0 ? t[..(end + 1)] : t;
        if (s.Length > maxLen)
        {
            var slice = s[..maxLen];
            var space = slice.LastIndexOf(' ');
            s = (space > 0 ? slice[..space] : slice).TrimEnd(' ', ',', ';', ':');
            // Puntos suspensivos al recortar. Sin esto el fragmento sale pelado y
            // se lee como un error, no como una frase cortada: el 10-sep-2026 un
            // reel mostraba "…está en producción temprana, con una ventana de" y
            // ahí terminaba, quemado sobre el video.
            s += "…";
        }
        return s;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private sealed record FactDto(
        [property: JsonPropertyName("etiqueta")] string? Etiqueta,
        [property: JsonPropertyName("dato")]     string? Dato,
        [property: JsonPropertyName("detalle")]  string? Detalle);

    private sealed record RewriteDto(
        [property: JsonPropertyName("tipo")]       string? Tipo,
        [property: JsonPropertyName("datos")]      List<FactDto>? Datos,
        [property: JsonPropertyName("hook")]       string? Hook,
        [property: JsonPropertyName("cuando")]     string? Cuando,
        [property: JsonPropertyName("donde")]      string? Donde,
        [property: JsonPropertyName("resumen")]    string? Resumen,
        [property: JsonPropertyName("headline")]   string? Headline,
        [property: JsonPropertyName("lede")]       string? Lede,
        [property: JsonPropertyName("key_points")] List<string>? KeyPoints,
        [property: JsonPropertyName("caption")]    string? Caption,
        [property: JsonPropertyName("hashtags")]   List<string>? Hashtags);
}
