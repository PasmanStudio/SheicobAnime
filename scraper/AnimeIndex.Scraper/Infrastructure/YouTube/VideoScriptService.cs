using System.Text;
using System.Text.Json;
using AnimeIndex.Scraper.Infrastructure.AiRewrite;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.YouTube;

/// <summary>
/// Fuentes → <see cref="VideoPlan"/> en DOS llamadas a Gemini, sin grounding:
///   1. investigación + guion (la IA lee las fuentes juntas y escribe la narración),
///   2. storyboard + metadatos de YouTube (parte el guion en escenas y elige qué se ve).
/// Una llamada por escena sería caro e innecesario: el storyboard sale entero de una vez.
/// </summary>
public sealed class VideoScriptService(GeminiClient gemini, ILogger<VideoScriptService> logger)
{
    private const int WordsPerMinute = 150;

    private const string Voice = """
        Escribes para "Sheicob Anime", un canal de YouTube de anime para toda Latinoamérica.
        Idioma: español latino NEUTRO, como un doblaje mexicano. Tuteo ("tú", "puedes").
        Prohibido el voseo ("vos", "podés"), los modismos argentinos o españoles ("che",
        "vale", "tío", "flipar") y el inglés innecesario. Tono: cercano, con ritmo, sin
        exagerar. El texto se lee en voz alta: frases cortas, sin listas, sin emojis,
        sin paréntesis ni abreviaturas; los números y años se escriben como se dicen
        cuando ayuda a la lectura.
        """;

    /// <param name="styleExample">
    /// Transcripción de cómo habla el narrador de la voz clonada. La voz se
    /// clona bien, pero la cadencia sale del TEXTO: con un guion literario el
    /// clon suena distinto al original; con uno escrito como el narrador
    /// (preguntas, "sin embargo", "en primer lugar", "de hecho") se parece mucho
    /// más (prueba de oído del 24-nov-2026).
    /// </param>
    /// <param name="wordsPerMinute">Velocidad del narrador: Edge ~150, el clon ~200.</param>
    public async Task<VideoPlan> WriteAsync(
        VideoResearch research, int minutes, bool hasKeyArt, CancellationToken ct,
        string? styleExample = null, int wordsPerMinute = WordsPerMinute,
        IReadOnlyList<string>? comments = null, string? guide = null, string? brief = null)
    {
        // youtube/GUIA_VIDEO.md: lo aprendido revisando videos (qué mostrar cuando se
        // nombra algo, etc.). Va a las dos llamadas; crece con cada revisión.
        var guideBlock = string.IsNullOrWhiteSpace(guide) ? "" : "\n\nGUÍA DEL CANAL (obligatoria):\n" + guide.Trim();
        if (research.Sources.Count == 0)
            throw new InvalidOperationException("Sin fuentes no se escribe guion: la IA inventaría los datos.");

        var words = minutes * wordsPerMinute;
        // Lo que comentó la gente en el reel que originó el video: qué preguntan,
        // qué teorías tienen, qué les gustó. Se responde en el guion (sin citar nombres).
        var audience = comments is not { Count: > 0 } ? "" : $$"""

            LO QUE COMENTÓ EL PÚBLICO en el reel que originó este video (ordenado por likes).
            Usa sus dudas, teorías y opiniones para elegir qué explicar y responde las preguntas
            que se repiten, sin citar usuarios ni copiar comentarios textuales:
            {{string.Join("\n", comments.Take(60).Select(c => "- " + c.Replace('\n', ' ')))}}
            """;
        // youtube/briefs/<tema>.md: enfoque, datos verificados y lo que la gente pregunta,
        // teoriza y discute en foros. Se arma a mano (o con Claude) antes de pedir el guion.
        var briefBlock = string.IsNullOrWhiteSpace(brief) ? "" : $$"""

            BRIEF DEL VIDEO (manda sobre la estructura general). Sus datos verificados valen como
            fuente; las teorías de la gente son opiniones, no datos:
            {{brief.Trim()}}
            """;
        var style = string.IsNullOrWhiteSpace(styleExample) ? "" : $$"""

            ESTILO: escribe como habla este narrador. Copia su forma de construir las frases,
            sus conectores y su ritmo (no su contenido ni sus muletillas exactas en cada frase):
            "{{styleExample.Trim()}}"
            """;

        // ── 1. Investigación + guion ─────────────────────────────────────────
        var sources = new StringBuilder();
        for (var i = 0; i < research.Sources.Count; i++)
        {
            var s = research.Sources[i];
            sources.AppendLine($"### Fuente {i + 1}: {s.Name} ({s.Url})").AppendLine(s.Text).AppendLine();
        }

        var scriptSystem = Voice + """

            Eres investigador y guionista. Usas SOLO los datos de las fuentes que te paso:
            si algo no está en ellas, no lo afirmas. Si las fuentes se contradicen, lo dices.
            Devuelves JSON y nada más.
            """;
        var scriptPrompt = $$"""
            Tema del video: {{research.Topic}}
            El video completo dura {{minutes}} minutos ({{words}} palabras) y se escribe POR TRAMOS:
            abajo de todo dice qué bloques te tocan ahora.

            PREGUNTA GUÍA: antes de escribir, elige UNA pregunta que el video responde recién al final
            y ponla en "question". Nace de algo raro o contradictorio de las fuentes, o de lo que la
            gente discute, nunca de la noticia en sí. Ejemplo: "¿quién escribió la carta, si no es la
            letra de su madre?". Lo que no ayude a responderla, se corta.

            MAPA DEL VIDEO, para que sepas qué va en cada tramo. Escribe solo los que te tocan:
            {{Outline(words)}}

            CÓMO SE CUENTA:
            - CUENTA, no resumas: qué pasa, por qué importa y qué duda deja.
            - TONO: un amigo que sabe mucho y lo cuenta tranquilo. La tensión la pone el dato, no el
              adjetivo. Como mucho un adjetivo fuerte por párrafo, y verbos simples: "dice", "encuentra",
              "baja", no "revela", "desata", "arrebata", "destroza".
            - Nada de metáforas solemnes ("una herida colosal", "un cobro despiadado", "devorado por la
              oscuridad") ni absolutos de adorno ("por completo", "absolutamente", "jamás", "único").
            - Una idea por frase. Casi ninguna pasa de 20 palabras. Después de una larga, una muy corta.
            - Las pistas se dejan caer sin explicarlas y se cobran en "teorías". Si una pista ya se
              interpretó antes, la teoría no sorprende: muestra el hecho, hazlo notar y sigue.
            - Solo hechos del brief o de las fuentes. Si no recuerdas bien quién, cuándo o qué parte del
              cuerpo, cuéntalo más general. Una frase sin dato es mejor que un dato inventado.

            EJEMPLO DEL TONO (otra serie: copia cómo suena, no lo que dice):
            <ejemplo>
            David tiene una sola persona en el mundo: su madre. Ella trabaja turnos dobles para pagarle un
            colegio donde nadie lo quiere. Él lo sabe, y por eso aguanta. Hasta que un día, volviendo a casa,
            hay un tiroteo en la autopista.

            Ella no estaba en ningún bando. Solo pasaba por ahí.

            Y aquí hay un detalle que casi nadie mira. Entre las cosas de su madre, David encuentra un
            implante militar. ¿Qué hacía una paramédica con algo así? Guárdate esa pregunta, porque la serie
            tarda en contestarla. Él no pregunta. Se lo pone en la espalda.

            Puedes pensar que es valentía. Yo creo que es otra cosa. Cuando ya no te queda nadie a quien
            cuidar, el miedo deja de servir para algo.
            </ejemplo>

            - Entre un bloque y el siguiente tiene que caber "pero" o "por eso". Si solo cabe "además", reordena.
            - Cada bloque termina abriendo la duda que responde el siguiente ("opens").
            - Un personaje entra con quién es, qué quiere y qué le cuesta. Si no alcanza para eso, no lo nombres.
            - Las reglas del mundo se explican con lo que le pasó a alguien, no con una lista.
            - Fechas, premios, estudio y equipo: como mucho tres frases en todo el video.
            - Mezcla frases largas con otras de tres a seis palabras. Háblale a quien mira, con
              fórmulas siempre distintas: ninguna muletilla ni frase hecha aparece dos veces en el video.
            - Cada dato se cuenta UNA vez, en el bloque que le toca. Después solo se lo menciona de paso.
            - PROHIBIDO el relleno: "tan X como Y" de adorno, "complica el panorama", "deja cicatrices
              imborrables", "rostros desconocidos", "vale la pena recordar", "una joya", "nos ha volado la
              cabeza", "¿quién no recuerda...?". Prueba: si la frase sirve igual para otro anime, bórrala
              o ponle el dato concreto.
            - Violencia con sobriedad, sin detalle gráfico (nada de sangre ni cuerpos destrozados). Nada sexual.
            - Si el brief y una fuente no coinciden, vale el brief. La interpretación de un blog no es un dato.

            LO QUE PIENSA LA GENTE (si el brief o los comentarios lo traen):
            - Las preguntas que más se repiten se responden en el bloque donde surgen, no en una sección aparte.
            - Presenta de dos a cuatro teorías de los fans como opciones que compiten. De cada una di qué la
              apoya y qué la debilita, y al final elige una y explica por qué con pistas que YA salieron.
            - Atribúyelas en general y sin exagerar: "hay fans que creen", "en foros japoneses se repite".
              Sin nombres de usuario ni frases copiadas. Solo di "ustedes" si los comentarios son del reel propio.
            - Una teoría NUNCA se cuenta como hecho: avisa que no está confirmada. Si un dato del brief la
              desmiente, dilo. Lo que la gente entiende mal, acláralo con respeto.
            - Lo que el brief marca como "dejar afuera" (spoilers, polémicas) no se menciona ni se insinúa.

            El CIERRE termina con una idea fuerte sobre el tema o con una pregunta concreta que divida
            opiniones, si puede ser con las opciones a la vista ("¿A, B o alguien que todavía no conocemos?"),
            y ahí se corta: la última frase del video es esa idea o esa pregunta. PROHIBIDO pedir like,
            suscripción, campanita o compartir, y nombrar el canal: de eso se encarga la pantalla final.
            {{style}}
            {{audience}}
            {{briefBlock}}

            Devuelve exactamente este JSON, con todas las claves en cada elemento:
            {
              "question": "la pregunta guía",
              "facts": [ { "fact": "dato verificado", "source": 1 } ],
              "script": [ { "section": "nombre del bloque", "narration": "texto a leer, con párrafos completos", "opens": "duda que deja abierta" } ]
            }
            En "script" van SOLO los bloques del tramo que te toca, uno por elemento, en orden y con su
            nombre exacto en "section".

            FUENTES:
            {{sources}}
            """;

        var scriptJson = await WriteScriptAsync(scriptSystem + guideBlock, scriptPrompt, words, ct);
        if (briefBlock.Length > 0) 
        {
            // Primero el estilo y al final los datos: lo último que se toca tiene que ser verdad.
            scriptJson = await ReviseAsync("estilo", StyleReview, scriptJson, briefBlock, ct);
            scriptJson = await ReviseAsync("datos", FactReview, scriptJson, briefBlock + "\n\nFUENTES:\n" + sources, ct);
        }
        var scriptWords = NarrationWords(scriptJson) ?? 0;

        // ── 2. Storyboard + metadatos ────────────────────────────────────────
        var keyArtRule = hasKeyArt
            ? """Hay arte oficial del anime: usa "visual": "keyart" en el gancho, en el cierre y en hasta 1 de cada 5 escenas del medio."""
            : """No hay arte oficial: todas las escenas usan "visual": "ai".""";

        var boardSystem = Voice + """

            Ahora eres director de video. Recibes un guion y lo conviertes en un storyboard.
            Devuelves JSON y nada más.
            """;
        var boardPrompt = $$"""
            Parte este guion en escenas de 1 a 3 frases (entre 6 y 15 segundos leídas en voz alta).
            Copia la narración TAL CUAL, sin resumir ni agregar nada: la suma de las escenas es el guion completo.

            Para cada escena decide QUÉ SE VE y CUÁNDO, en "shots": la imagen cambia en el
            momento en que la voz DICE lo que se muestra, no cada tantos segundos. Recorre la
            narración palabra por palabra y crea una toma por cada cosa que se nombra o afirma:
            - "at": las 1 a 4 palabras de la narración desde donde va la toma, copiadas
              EXACTAMENTE (mismas letras, tildes y orden; sin resumir ni traducir). Son las
              palabras que NOMBRAN la cosa ("entre Studio Trigger", "ganó el Anime", "David Martínez").
              La primera toma de la escena va con las primeras palabras de la escena.
            - "show": qué se muestra, con UNO de estos prefijos:
              · "poster: <título oficial>" cuando se nombra una serie, temporada, película o videojuego
                ("poster: Cyberpunk: Edgerunners 2", "poster: Cyberpunk 2077");
              · "logo: <empresa>" cuando se nombra un estudio, empresa o plataforma; si se nombran
                juntas, en una sola toma con "+" ("logo: Studio Trigger + CD Projekt Red");
              · "card: <dato corto> | <contexto> | <poster: o character: opcional>" cuando se dice un
                premio, cifra, fecha, récord o anuncio: el dato en pocas palabras, como placa
                ("card: Anime del Año | Crunchyroll Anime Awards 2023 | poster: Cyberpunk: Edgerunners",
                "card: 10 episodios | Estreno: septiembre de 2022"). Usa SOLO datos que dice la narración;
              · "character: <nombre completo>" cuando se nombra a un personaje ("character: Lucy");
              · "scene: <descripción visual EN INGLÉS>" para lo que no tiene nombre: un lugar, una
                acción, un ambiente. Palabras concretas que se vean (personas, acción, lugar, colores),
                sin nombres propios: se busca entre los planos de los videos oficiales
                ("futuristic city skyline at night", "a man and a woman embracing under neon lights");
              · "ai: <prompt en inglés>" SOLO para una idea abstracta sin imagen real (el paso del
                tiempo, una emoción), como mucho 1 de cada 6 escenas; sin nombres reales ni texto.
            - Ritmo: una toma cada 2 a 4 segundos (unas 3 palabras por segundo). Dos tomas de una
              escena no pueden arrancar a menos de 4 palabras de distancia: si dos cosas se nombran
              juntas, van en una sola toma. Entre menciones, una toma "scene:" que ilustre la frase.
            - "visual": la imagen de respaldo de la escena. {{keyArtRule}}

            Además escribe para YouTube: un título de menos de 70 caracteres que despierte
            curiosidad sin mentir, una descripción de 2 párrafos (sin links) y 8 a 12 tags.

            MINIATURA: en "thumbnail" va lo que se ve en la miniatura, junto al título.
            - "characters": 1 o 2 personajes con nombre que son el centro del video (nombre completo,
              como en "character:"); vacío si el video no es sobre personajes.
            - "text": el gancho, 1 a 4 palabras EN MAYÚSCULAS que COMPLETAN el título sin repetirlo
              (si el título dice "el secreto de X", el gancho no vuelve a decir "secreto"): una
              pregunta corta, una tensión o un dato fuerte ("¿AMOR O TRAICIÓN?", "ANTES DE TODO",
              "NADIE LO VIO"). Marca UNA palabra entre asteriscos para resaltarla en amarillo
              ("ANTES DE *TODO*"). Tiene que estar respaldado por el guion: nada que el video no muestre.
            - "alternative": otro gancho distinto, con las mismas reglas (para probar cuál funciona mejor).

            MÚSICA DE FONDO: en "mood" elige UNO según el tono del video: epic (acción, anuncios
            grandes), dark (teorías, misterio, polémicas), upbeat (curiosidades, comedia),
            chill (slice of life, notas tranquilas), emotional (drama, despedidas, homenajes).

            PRONUNCIACIÓN: la narración la lee una voz sintética que pronuncia TODO como español.
            En "foreignTerms" lista cada nombre o término extranjero de la narración, tal como
            aparece escrito, con su idioma:
            - japonés en romaji ("lang": "ja"): solo el término; la ortografía para la voz la
              calcula el sistema con reglas fijas, NO escribas "say".
            - inglés u otro idioma ("lang": "en", etc.): agrega "say" con cómo lo diría un narrador
              de doblaje latino, escrito con ortografía española y SIN tildes salvo que el acento
              caiga donde el español no lo pondría (Weak Kingsley → Uik Kingsli, Chainsaw → Cheinso,
              Family → Fámili). Si ya se lee bien en español (Netflix, Lucy), "say" igual al término.
            Lista TODOS los nombres y términos extranjeros (personajes, series, lugares, estudios,
            técnicas), aunque se lean bien: con esa lista se arma un audio de control.

            Devuelve exactamente este JSON:
            {
              "title": "...",
              "description": "...",
              "tags": ["..."],
              "mood": "epic|dark|upbeat|chill|emotional",
              "thumbnail": { "characters": ["..."], "text": "...", "alternative": "..." },
              "foreignTerms": [ { "term": "Jujutsu Kaisen", "lang": "ja" }, { "term": "Weak Kingsley", "lang": "en", "say": "Uik Kingsli" } ],
              "scenes": [ { "narration": "...", "visual": "ai|keyart",
                            "shots": [ { "at": "palabras exactas", "show": "poster: ...|logo: ...|card: ...|character: ...|scene: ...|ai: ..." } ] } ]
            }

            GUION:
            {{scriptJson}}
            """;

        var board = await AskAsync(boardSystem + guideBlock, boardPrompt, ct);
        var boardJson = GeminiClient.ExtractJsonObject(board.Text);
        var plan = VideoPlan.Parse(boardJson);
        plan.Sources = research.Sources.Select(s => s.Url).ToList();
        plan.Pronunciations = PronunciationsFrom(boardJson);
        plan.CheckTerms = ForeignTermsFrom(boardJson);
        logger.LogInformation("Storyboard ({Model}): {Scenes} escenas, título \"{Title}\"",
            board.Model, plan.Scenes.Count, plan.Title);
        // El storyboard tiene que copiar la narración entera: si la resume, el video sale corto.
        var boardWords = plan.Scenes.Sum(s => s.Narration.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
        if (boardWords < scriptWords * 95 / 100)
            logger.LogWarning("El storyboard recortó la narración: {Board} de {Script} palabras", boardWords, scriptWords);
        else
            logger.LogInformation("Narración final: {Words} palabras", boardWords);
        var shots = plan.Scenes.Sum(s => s.Shots?.Count ?? 0);
        var lost = plan.Scenes.Sum(s => (s.Shots ?? []).Count(sh =>
            ShotTiming.FindAnchor(s.Narration, new double[ShotTiming.Tokens(s.Narration).Count], sh.At) is null));
        logger.LogInformation("Tomas ancladas: {Shots} ({Lost} con palabras que no están en la narración)", shots, lost);
        return plan;
    }

    /// <summary>Bloques del guion y qué parte del total de palabras lleva cada uno (suman 100).</summary>
    private static readonly (string Section, int Percent, string What)[] Blocks =
    [
        // 17-dic-2026: el usuario quiere abrir saludando a la comunidad, con su tono
        // (grabación: «Muy, pero muy muy buen día, Sheicobs. En el día de hoy quería que
        // exploremos la siguiente teoría sobre este anime»). Sin esto arrancaba "de una".
        ("saludo", 2, "saluda a la comunidad, los Sheicobs, con calidez y energía tranquila, como «Muy, pero muy buen día, Sheicobs» (cambia la fórmula en cada video: no siempre la misma), y en una frase di de qué van a hablar hoy, sin responderlo. Español neutro, sin voseo"),
        ("gancho", 6, "la contradicción en dos frases cortas, con un hecho concreto. Sin \"en este video\". Si hay spoilers, avisa de qué"),
        ("regla", 11, "lo mínimo del mundo para entender qué está en juego"),
        ("pista", 14, "de dónde nace la pregunta guía"),
        ("giro", 16, "uno o dos datos que cambian cómo se entiende lo anterior"),
        ("precio", 19, "qué perdió cada personaje para llegar hasta acá"),
        ("detalle", 8, "algo que casi nadie notó y que va a servir para la teoría"),
        ("teorías", 14, "las teorías de la gente, una contra otra, y la del canal"),
        ("novedad", 6, "la película, temporada o video que motiva el tema"),
        ("cierre", 4, "una idea fuerte y la pregunta para comentar"),
    ];

    /// <summary>Los bloques con su cantidad de palabras, para el prompt. Público para tests.</summary>
    public static string Outline(int words) => string.Join("\n", Blocks.Select((b, i) =>
        $"{i + 1}. {b.Section} (~{words * b.Percent / 100} palabras): {b.What}."));

    /// <summary>
    /// Una llamada a Gemini que aguanta la saturación: el cliente reintenta un 503 a los pocos
    /// segundos y no alcanza (corrida 49957614318: se perdió la verificación). Acá se espera más.
    /// </summary>
    private async Task<GeminiResult> AskAsync(string system, string prompt, CancellationToken ct)
    {
        for (var i = 1; ; i++)
        {
            try
            {
                return await gemini.GenerateDetailedAsync(system, prompt, useWebSearch: false, ct: ct);
            }
            catch (InvalidOperationException ex) when (i < 4 && ex.Message.Contains("(503)", StringComparison.Ordinal))
            {
                logger.LogWarning("Gemini saturado (503): espero {S} s y reintento", 30 * i);
                await Task.Delay(TimeSpan.FromSeconds(30 * i), ct);
            }
        }
    }

    /// <summary>Qué bloques se escriben juntos en cada llamada (índices de <see cref="Blocks"/>).</summary>
    private static readonly int[][] Parts = [[0, 1, 2], [3, 4], [5, 6], [7, 8, 9]];

    /// <summary>
    /// Escribe el guion por tramos, con lo ya escrito a la vista. En una sola llamada Gemini
    /// devuelve ~650 palabras se le pida lo que se le pida, incluso pidiéndole ampliar el
    /// borrador (corrida 49956035725, 16-dic-2026: 601, 671 y 680 de 2.000). Un tramo que viene
    /// sin narración o corto se pide una vez más.
    /// </summary>
    private async Task<string> WriteScriptAsync(string system, string prompt, int words, CancellationToken ct)
    {
        string? question = null;
        var facts = new List<JsonElement>();
        var script = new List<JsonElement>();

        for (var p = 0; p < Parts.Length; p++)
        {
            var part = Parts[p];
            var target = part.Sum(b => words * Blocks[b].Percent / 100);
            var soFar = script.Count == 0 ? "Todavía nada: este es el primer tramo."
                : $"Pregunta guía: {question}\n" + string.Join("\n\n", script.Select(b => b.GetProperty("narration").GetString()));
            var blocks = string.Join("\n", part.Select(b =>
                $"- {Blocks[b].Section}: {words * Blocks[b].Percent / 100} palabras. {Blocks[b].What}."));
            var open = p < Parts.Length - 1 ? " No cierres el video: sigue en el próximo tramo." : "";
            var ask = $$"""
                {{prompt}}

                YA ESCRITO (continúa desde acá; no lo repitas ni lo resumas, y usa sus pistas):
                {{soFar}}

                TE TOCA AHORA el tramo {{p + 1}} de {{Parts.Length}}, solo estos bloques:
                {{blocks}}
                El tramo suma {{target}} palabras como mínimo.{{open}}
                """;

            string? best = null;
            var bestWords = 0;
            var retry = "";
            for (var i = 1; i <= 3 && bestWords < target * 90 / 100; i++)
            {
                var answer = await AskAsync(system, ask + retry, ct);
                string? json = null;
                int? count = null;
                try
                {
                    json = GeminiClient.ExtractJsonObject(answer.Text);
                    count = NarrationWords(json);
                    // Corrida 49956803400: el primer tramo trajo otros bloques y el video arrancó sin gancho.
                    if (count is not null && !HasSections(json, part.Select(b => Blocks[b].Section)))
                    {
                        logger.LogWarning("Guion, tramo {Part}: no trajo los bloques pedidos", p + 1);
                        count = null;
                    }
                }
                catch (JsonException ex)
                {
                    logger.LogWarning("Guion: la respuesta no es JSON válido ({Error})", ex.Message);
                }
                logger.LogInformation("Guion ({Model}), tramo {Part}, intento {I}: {Words} palabras (objetivo {Target})",
                    answer.Model, p + 1, i, count?.ToString() ?? "sin narración", target);
                if (count > bestWords) (best, bestWords) = (json, count.Value);
                retry = best is null ? "" : $"""


                    Tu intento anterior tuvo {bestWords} palabras y hacen falta {target}. Escríbelo de nuevo más
                    desarrollado: más escena, más razonamiento en voz alta, más preguntas a quien mira. Sin relleno.
                    {best}
                    """;
            }
            if (best is null)
                throw new InvalidOperationException($"Gemini no devolvió un tramo {p + 1} usable.");

            using var doc = JsonDocument.Parse(best);
            if (question is null && doc.RootElement.TryGetProperty("question", out var q) && q.ValueKind == JsonValueKind.String)
                question = q.GetString();
            if (doc.RootElement.TryGetProperty("facts", out var f) && f.ValueKind == JsonValueKind.Array)
                facts.AddRange(f.EnumerateArray().Select(e => e.Clone()));
            script.AddRange(doc.RootElement.GetProperty("script").EnumerateArray().Select(e => e.Clone()));
        }

        var full = JsonSerializer.Serialize(new { question, facts, script }, Readable);
        var total = NarrationWords(full) ?? 0;
        if (total < words * 90 / 100)
            logger.LogWarning("El guion quedó corto: {Words} de {Target} palabras", total, words);
        else
            logger.LogInformation("Guion completo: {Words} palabras (objetivo {Target})", total, words);
        return full;
    }

    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string StyleReview = """
        Eres editor de guiones de YouTube. Busca en el GUION, de principio a fin:
        - frases infladas: adjetivos dramáticos amontonados, metáforas solemnes, absolutos de adorno;
        - muletillas o fórmulas que aparecen más de una vez (deja la primera, cambia las otras);
        - un hecho contado dos veces (la segunda queda como una mención de pocas palabras);
        - frases de más de 25 palabras que se entienden mejor partidas en dos o tres;
        - pistas explicadas antes del bloque "teorías": deja el hecho y quita la interpretación;
        - explicaciones sobre quién habla ("la postura del canal", "en este recorrido"): di "yo creo".
        Son las frases que un narrador cercano y tranquilo no diría así. Corrige entre 15 y 40.
        """;

    private const string FactReview = """
        Eres verificador de datos. Contrasta CADA afirmación del GUION sobre la historia o la producción
        con el BRIEF y las FUENTES (si no coinciden, vale el brief). Busca:
        - datos que los contradicen, o quién hizo qué al revés;
        - datos que no aparecen en ninguno de los dos: quítalos o cuéntalo más general;
        - teorías contadas como hechos;
        - temas marcados para dejar afuera;
        - género asignado a quien no lo tiene;
        - violencia gráfica: cuenta lo mismo con sobriedad.
        La corrección NUNCA agrega un dato nuevo ni cambia lo que le pasó a un personaje.
        """;

    /// <summary>
    /// Relee el guion con una consigna y devuelve reemplazos puntuales, no el guion entero, para
    /// que no lo acorte. Si falla, el guion sigue como estaba.
    /// </summary>
    private async Task<string> ReviseAsync(string name, string task, string scriptJson, string reference, CancellationToken ct)
    {
        try
        {
            var answer = await AskAsync(
                task,
                $$"""
                Para cada corrección copia en "wrong" la frase EXACTA del guion (completa, letra por letra,
                o varias seguidas del mismo bloque) y en "right" cómo queda, en español neutro con tuteo.
                No acortes el guion: lo que quitas en una frase inflada lo ocupa una idea concreta que ya esté
                en el brief. Si no hay nada que corregir, "fixes" va vacío. Devuelve JSON y nada más:
                { "fixes": [ { "wrong": "...", "right": "...", "why": "en pocas palabras" } ] }
                {{reference}}

                GUION:
                {{scriptJson}}
                """, ct);
            var (text, applied) = ApplyFixes(scriptJson, GeminiClient.ExtractJsonObject(answer.Text));
            foreach (var fix in applied) logger.LogInformation("Corrección de {Name}: {Fix}", name, fix);
            logger.LogInformation("Revisión de {Name}: {N} correcciones, {Words} palabras", name, applied.Count, NarrationWords(text));
            return text;
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or InvalidOperationException)
        {
            logger.LogWarning(ex, "La revisión de {Name} falló: leer el guion a mano", name);
            return scriptJson;
        }
    }

    /// <summary>
    /// Aplica los reemplazos dentro de las narraciones, solo si la frase aparece tal cual y sin
    /// que el guion baje del 95 % de sus palabras (corrida 49970372406: la revisión de estilo le
    /// sacó 400 y el video quedaba por debajo de los 9 minutos). Público para tests.
    /// </summary>
    public static (string Script, List<string> Applied) ApplyFixes(string scriptJson, string fixesJson)
    {
        var applied = new List<string>();
        var root = System.Text.Json.Nodes.JsonNode.Parse(scriptJson)!;
        using var doc = JsonDocument.Parse(fixesJson);
        if (root["script"] is not System.Text.Json.Nodes.JsonArray blocks
            || !doc.RootElement.TryGetProperty("fixes", out var fixes) || fixes.ValueKind != JsonValueKind.Array)
            return (scriptJson, applied);

        static string S(JsonElement e, string key) =>
            e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

        static int Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        var spare = Math.Max(10, (NarrationWords(scriptJson) ?? 0) * 5 / 100); // palabras que todavía se pueden perder

        foreach (var fix in fixes.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object))
        {
            var (wrong, right) = (S(fix, "wrong"), S(fix, "right"));
            if (wrong.Length < 10 || right.Length == 0 || wrong == right) continue;
            var lost = Words(wrong) - Words(right);
            if (lost > 0 && lost > spare) continue;
            foreach (var block in blocks)
            {
                var narration = block?["narration"]?.GetValue<string>();
                if (narration is null || !narration.Contains(wrong, StringComparison.Ordinal)) continue;
                block!["narration"] = narration.Replace(wrong, right, StringComparison.Ordinal);
                spare -= lost;
                applied.Add($"«{wrong}» → «{right}» ({S(fix, "why")})");
                break;
            }
        }
        return (root.ToJsonString(Readable), applied);
    }

    /// <summary>¿El tramo trae exactamente estos bloques, en orden? Público para tests.</summary>
    public static bool HasSections(string scriptJson, IEnumerable<string> sections)
    {
        using var doc = JsonDocument.Parse(scriptJson);
        return doc.RootElement.GetProperty("script").EnumerateArray()
            .Select(b => b.TryGetProperty("section", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()!.Trim().ToLowerInvariant() : "")
            .SequenceEqual(sections);
    }

    /// <summary>Palabras de la narración; null si algún bloque vino sin texto. Público para tests.</summary>
    public static int? NarrationWords(string scriptJson)
    {
        using var doc = JsonDocument.Parse(scriptJson);
        if (!doc.RootElement.TryGetProperty("script", out var script)
            || script.ValueKind != JsonValueKind.Array || script.GetArrayLength() == 0)
            return null;
        var total = 0;
        foreach (var block in script.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object
                || !block.TryGetProperty("narration", out var n) || n.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(n.GetString()))
                return null;
            total += n.GetString()!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        }
        return total;
    }

    /// <summary>
    /// "foreignTerms" del storyboard → glosario para la voz. Lo japonés lo
    /// convierte <see cref="JapaneseRespeller"/> (reglas fijas: Gemini
    /// inventaba tildes como "Shinguéki"); lo inglés usa el "say" de Gemini.
    /// Público para tests.
    /// </summary>
    public static Dictionary<string, string> PronunciationsFrom(string storyboardJson)
    {
        var result = new Dictionary<string, string>();
        using var doc = JsonDocument.Parse(storyboardJson);
        if (!doc.RootElement.TryGetProperty("foreignTerms", out var terms) || terms.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var t in terms.EnumerateArray())
        {
            var term = t.TryGetProperty("term", out var tv) ? tv.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(term)) continue;
            var lang = t.TryGetProperty("lang", out var lv) ? lv.GetString() ?? "" : "";
            var say = lang.Equals("ja", StringComparison.OrdinalIgnoreCase)
                ? JapaneseRespeller.Respell(term)
                : t.TryGetProperty("say", out var sv) ? sv.GetString()?.Trim() : null;
            if (!string.IsNullOrEmpty(say) && say != term) result[term] = say;
        }
        return result;
    }

    /// <summary>Todos los términos de "foreignTerms", cambien o no al leerse: la lista del audio de control. Público para tests.</summary>
    public static List<string> ForeignTermsFrom(string storyboardJson)
    {
        using var doc = JsonDocument.Parse(storyboardJson);
        if (!doc.RootElement.TryGetProperty("foreignTerms", out var terms) || terms.ValueKind != JsonValueKind.Array)
            return [];
        return terms.EnumerateArray()
            .Select(t => t.TryGetProperty("term", out var tv) ? tv.GetString()?.Trim() : null)
            .OfType<string>().Where(t => t.Length > 0).Distinct().ToList();
    }
}
