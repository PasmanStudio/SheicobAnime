using System.Text;
using AnimeIndex.Api.Data;
using AnimeIndex.Api.Data.Entities;
using AnimeIndex.Scraper.Infrastructure;
using AnimeIndex.Scraper.Infrastructure.AiRewrite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.Instagram;

/// <summary>
/// Publishes pending anime news items to Instagram as:
///   • Reel de noticias (slideshow/tráiler: cover + puntos clave + CTA, con
///     música por IA y share_to_feed) — la noticia MÁS RELEVANTE del pool lo
///     gana. El formato de cada corrida lo decide AnimeNews__RunFormat (lo
///     setea el cron: desde sep-2026 todas las corridas del día son reel — el feed
///     medía 2 % del alcance y 1 seguidor en 4 meses); sin ese env var rige el
///     dedup original de máx. un reel por 24 h. La noticia del
///     reel NO publica además el carrusel: sería la misma noticia dos veces en
///     el feed. Si el reel falla, el carrusel actúa de respaldo.
///   • A single feed post / carousel (1080×1080) para el resto.
///   • A story (1080×1920) siempre.
///
/// Con Instagram__NewsRequireVideo (default desde oct-2026) nada de lo
/// anterior sale sin video: se publica reel con video + story, o nada — ver
/// PublishVideoOnlyAsync.
///
/// Errors are caught per-item so a failure on one doesn't block the rest.
/// </summary>
public partial class AnimeNewsPublisherService(
    AppDbContext db,
    InstagramSettings igSettings,
    AnimeNewsSettings newsSettings,
    MetaGraphApiClient api,
    AnimeNewsImageService imageService,
    InstagramVideoService videoService,
    ReelMusicService musicService,
    TrailerDownloadService trailerService,
    NewsRewriteService rewriter,
    GeminiClient gemini,
    AiSettings aiSettings,
    IHttpClientFactory httpFactory,
    ILogger<AnimeNewsPublisherService> logger)
{
    // Meta procesa video asíncrono y puede tardar varios minutos
    private static readonly TimeSpan VideoProcessingTimeout = TimeSpan.FromMinutes(6);

    /// <param name="items">Pool de candidatos pendientes (puede ser mayor a
    /// MaxPerRun — acá se capa). Si el Reel del día está disponible, la noticia
    /// MÁS RELEVANTE del pool (IA/heurística) se procesa primero y se lo lleva.</param>
    public async Task PublishPendingAsync(
        IReadOnlyList<AnimeNewsItem> items, CancellationToken ct = default)
    {
        if (!igSettings.IsConfigured)
        {
            logger.LogInformation("Instagram not configured — skipping news publisher");
            return;
        }
        if (items.Count == 0) return;

        if (RequiresVideo)
        {
            await PublishVideoOnlyAsync(items, ct);
            return;
        }

        var batch = await SelectBatchAsync(items, ct);
        logger.LogInformation("AnimeNews: publishing {Count} news item(s) to Instagram ({Pool} candidatas)",
            batch.Count, items.Count);

        foreach (var item in batch)
        {
            if (ct.IsCancellationRequested) break;
            await PublishItemAsync(item, ct);
        }
    }

    // ── Corridas con video obligatorio ────────────────────────────────────────

    private bool RequiresVideo =>
        igSettings.NewsRequireVideo && igSettings.NewsReelEnabled && igSettings.TrailerReelEnabled
        && !newsSettings.IsPostRun;

    /// <summary>
    /// Publica SOLO noticias con video. Recorre el pool de la más relevante a
    /// la menos relevante y se queda con la primera que consiga video; si
    /// ninguna de las <see cref="AnimeNewsSettings.MaxVideoAttempts"/> lo
    /// consigue, la corrida no publica nada. Pedido del usuario (oct-2026): del
    /// 1 al 5-oct, 15 de 32 reels salieron como slideshow sin video, y una
    /// publicación sin video "no tiene sentido" para la cuenta.
    /// </summary>
    private async Task PublishVideoOnlyAsync(IReadOnlyList<AnimeNewsItem> items, CancellationToken ct)
    {
        // Corridas manuales sin formato: el dedup de máx. 1 reel por 24 h sigue
        // valiendo (las del cron vienen con RunFormat=reel y no lo usan).
        if (!newsSettings.IsReelRun)
        {
            try
            {
                if (await db.AnimeNewsItems.AnyAsync(
                        n => n.IgReelMediaId != null && n.IgPostedAt >= DateTime.UtcNow.AddHours(-24), ct))
                {
                    logger.LogInformation("AnimeNews: ya hubo reel en las últimas 24 h — no se publica nada");
                    return;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "AnimeNews: dedup query falló — asumo reel ya publicado hoy");
                return;
            }
        }
        else
        {
            var now = DateTime.UtcNow;
            var recent = (await db.AnimeNewsItems
                    .Where(n => n.IgReelMediaId != null && n.IgPostedAt >= now.AddHours(-24))
                    .Select(n => new { PostedAt = n.IgPostedAt!.Value, n.SourceKey })
                    .ToListAsync(ct))
                .Select(r => (r.PostedAt, OfficialChannels.IsOfficialSource(r.SourceKey)))
                .ToList();
            if (ReelRunBlock(newsSettings, recent, now) is { } reason)
            {
                logger.LogInformation("AnimeNews: esta corrida no publica — {Reason}", reason);
                return;
            }
        }

        if (newsSettings.IsExpressRun)
        {
            var since = DateTime.UtcNow.AddHours(-newsSettings.ExpressMaxAgeHours);
            items = items
                .Where(i => OfficialChannels.IsOfficialSource(i.SourceKey) && i.PublishedAt >= since)
                .ToList();
            if (items.Count == 0)
            {
                logger.LogInformation("AnimeNews: express sin anuncios oficiales nuevos — no hay nada que publicar");
                return;
            }
        }

        var ordered = await OrderForVideoRunAsync(items, ct);
        if (ordered.Count == 0)
        {
            if (newsSettings.IsExpressRun)
                logger.LogInformation(
                    "AnimeNews: express sin publicación — ninguno de los {Pool} anuncios tiene fandom suficiente", items.Count);
            else
                logger.LogWarning(
                    "AnimeNews: CORRIDA SIN PUBLICACIÓN — las {Pool} candidatas eran repetidas o ajenas al anime", items.Count);
            return;
        }

        usedVideos = await LoadUsedVideosAsync(ct);
        var attempts = Math.Min(ordered.Count, Math.Max(1, newsSettings.MaxVideoAttempts));
        logger.LogInformation(
            "AnimeNews: corrida con video obligatorio — hasta {Attempts} de {Pool} candidatas",
            attempts, items.Count);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var budget = TimeSpan.FromMinutes(newsSettings.VideoSearchBudgetMinutes);
        var (published, tried, outOfTime) = await RunVideoAttemptsAsync(
            ordered, attempts, newsSettings.MaxPerRun, budget, () => clock.Elapsed,
            item => TryPublishWithVideoAsync(item, ct), ct);

        if (outOfTime)
            logger.LogWarning(
                "AnimeNews: se agotó el presupuesto de búsqueda ({Minutes} min) tras {Tried} noticia(s) — no se prueban más",
                newsSettings.VideoSearchBudgetMinutes, tried);

        // Todo es best-effort y la corrida termina verde igual: este warning es
        // la única señal de que hoy no salió nada.
        if (published == 0)
            logger.LogWarning(
                "AnimeNews: CORRIDA SIN PUBLICACIÓN — ninguna de las {Attempts} noticias probadas tuvo video usable",
                tried);
    }

    /// <summary>
    /// Por qué una corrida de reel no tiene que publicar, o null si puede.
    /// <paramref name="recent"/> son los reels de las últimas 24 h; el tope se
    /// cuenta por día de Argentina (UTC-3). Público estático para tests.
    /// </summary>
    public static string? ReelRunBlock(
        AnimeNewsSettings settings, IReadOnlyList<(DateTime PostedAt, bool Official)> recent, DateTime utcNow)
    {
        var today = recent.Where(r => r.PostedAt.AddHours(-3).Date == utcNow.AddHours(-3).Date).ToList();
        if (settings.MaxReelsPerDay > 0 && today.Count >= settings.MaxReelsPerDay)
            return $"ya salieron {today.Count} reels hoy (tope {settings.MaxReelsPerDay})";
        if (!settings.IsExpressRun) return null;

        var official = today.Count(r => r.Official);
        if (official >= settings.MaxExpressPerDay)
            return $"ya salieron {official} anuncios oficiales hoy";
        return recent.Any(r => r.PostedAt > utcNow.AddMinutes(-settings.ExpressMinGapMinutes))
            ? $"hubo un reel hace menos de {settings.ExpressMinGapMinutes} min"
            : null;
    }

    /// <summary>
    /// El bucle de intentos de una corrida con video obligatorio: prueba las
    /// noticias en orden hasta publicar <paramref name="maxPerRun"/>, agotar
    /// <paramref name="maxAttempts"/> o pasarse del <paramref name="budget"/>
    /// (que solo frena ANTES de arrancar otra noticia: la primera siempre se
    /// prueba). Público estático para tests.
    /// </summary>
    public static async Task<(int Published, int Tried, bool OutOfTime)> RunVideoAttemptsAsync<T>(
        IReadOnlyList<T> ordered, int maxAttempts, int maxPerRun, TimeSpan budget,
        Func<TimeSpan> elapsed, Func<T, Task<bool>> tryPublish, CancellationToken ct = default)
    {
        var published = 0;
        var tried = 0;
        for (var i = 0; i < Math.Min(maxAttempts, ordered.Count) && published < maxPerRun; i++)
        {
            if (ct.IsCancellationRequested) break;
            if (i > 0 && elapsed() > budget) return (published, tried, true);
            tried++;
            if (await tryPublish(ordered[i])) published++;
        }
        return (published, tried, false);
    }

    /// <summary>
    /// Estado de una noticia que no consiguió video. Si había videos y no se
    /// pudieron BAJAR (bot-check, 403), el video existe: queda "pending" para
    /// que la próxima corrida la reintente. Si no había ninguno, "skipped".
    /// Público estático para tests.
    /// </summary>
    public static (string Status, string Message) NoVideoOutcome(int candidatesFound) =>
        candidatesFound > 0
            ? ("pending", "Video encontrado pero no se pudo bajar — se reintenta en la próxima corrida")
            : ("skipped", "Sin video");

    /// <summary>
    /// La más relevante (IA/heurística) primero; después las que anuncian
    /// material audiovisual, que son las que más chances tienen de traer video;
    /// el resto, por score heurístico y a igual score de la más nueva a la más vieja.
    /// Las ajenas al anime no entran: quedan "skipped". Antes la regla "solo
    /// anime" valía para la ELEGIDA pero no para los reintentos, y por ahí se
    /// colaron Iron Man (3 veces), Fortnite o Sonic: en dic-2026 eran el 29 % de
    /// los reels. Puede devolver una lista vacía.
    /// </summary>
    private async Task<IReadOnlyList<AnimeNewsItem>> OrderForVideoRunAsync(
        IReadOnlyList<AnimeNewsItem> items, CancellationToken ct)
    {
        var (best, offTopic, repeated) = await PickMostRelevantAsync(items, ct);
        if (offTopic.Count > 0 || repeated.Count > 0)
        {
            foreach (var item in offTopic.Concat(repeated))
            {
                var why = offTopic.Contains(item) ? "Ajena al anime" : "Repite una noticia ya publicada";
                item.IgPostStatus = "skipped";
                item.ErrorMessage = why;
                logger.LogInformation("AnimeNews: descartada ({Why}) → [{Source}] \"{Title}\"",
                    why, item.SourceKey, Truncate(item.Title, 80));
            }
            await db.SaveChangesAsync(ct);
            items = items.Except(offTopic).Except(repeated).ToList();
        }
        // Sin elegida: express en la que nada vale un reel aparte.
        if (items.Count == 0 || best is null) return [];
        // Una express es una apuesta puntual: solo va la elegida.
        if (newsSettings.IsExpressRun) return [best];

        logger.LogInformation("AnimeNews: noticia del día para el reel → \"{Title}\"", Truncate(best.Title, 80));
        return OrderFallbacks(items, best, i => i.Title, i => i.Summary, i => i.PublishedAt);
    }

    /// <summary>
    /// Orden de prueba después de la elegida. Antes, después de las
    /// audiovisuales venía la más NUEVA, y la más nueva del pool solía ser una
    /// nota que ni es de anime: el 11-nov-2026 una corrida gastó 3 de sus 4
    /// intentos en "LEGO Ideas rechaza…", "Las cartas de Star Trek para Magic…"
    /// y "Un clip de GTA 6…" (run 43110886771). Con el score de por medio esas
    /// quedan al fondo. Público estático para tests.
    /// </summary>
    public static IReadOnlyList<T> OrderFallbacks<T>(
        IReadOnlyList<T> items, T best, Func<T, string> title, Func<T, string?> summary,
        Func<T, DateTime> publishedAt) where T : class =>
        items
            .OrderByDescending(i => ReferenceEquals(i, best) ? 1 : 0)
            .ThenByDescending(i => HasAudiovisualSignal(title(i)) ? 1 : 0)
            .ThenByDescending(i => HeuristicNewsScore($"{title(i)} {summary(i)}"))
            .ThenByDescending(publishedAt)
            .ToList();

    /// <summary>
    /// Consigue el video de la noticia y, solo si lo consiguió, la reescribe y
    /// publica reel + story. Devuelve true si el reel salió.
    /// Sin video la noticia queda "skipped" — salvo que haya habido candidatos
    /// que no se pudieron BAJAR (bot-check, 403): esa queda "pending" para que
    /// la próxima corrida la reintente, porque el video existe.
    /// </summary>
    private async Task<bool> TryPublishWithVideoAsync(AnimeNewsItem item, CancellationToken ct)
    {
        VideoAcquisition? video = null;
        try
        {
            var media = await GatherMediaAsync(item, ct);

            if (!await imageService.HasDecodableImageAsync(media.Images, ct))
            {
                item.IgPostStatus = "skipped";
                item.ErrorMessage = "No decodable image";
                logger.LogWarning("AnimeNews: skipping \"{Title}\" — no usable image could be downloaded",
                    Truncate(item.Title, 60));
                return false;
            }

            video = await AcquireVideoAsync(item, media.VideoUrls, media.TweetUrl, ct);
            if (video.ClipPath is null)
            {
                (item.IgPostStatus, item.ErrorMessage) = NoVideoOutcome(video.CandidatesFound);
                if (video.CandidatesFound > 0)
                    logger.LogWarning(
                        "AnimeNews: \"{Title}\" tiene {Count} video(s) pero ninguno bajó — queda pendiente",
                        Truncate(item.Title, 60), video.CandidatesFound);
                else
                    logger.LogInformation("AnimeNews: \"{Title}\" sin video — se prueba la siguiente noticia",
                        Truncate(item.Title, 60));
                return false;
            }

            // La reescritura (una llamada a Gemini) va DESPUÉS de tener el video:
            // las noticias sin video ya no gastan cuota.
            var content = await rewriter.RewriteAsync(item, ct);
            if (OfficialChannels.IsOfficialSource(item.SourceKey) && !IsPublishableTranslation(content))
            {
                // Sin la IA el texto de respaldo sería el título en japonés.
                item.IgPostStatus = "pending";
                item.ErrorMessage = "Sin traducción al español — se reintenta en la próxima corrida";
                logger.LogWarning("AnimeNews: \"{Title}\" quedó sin traducir — no se publica", Truncate(item.Title, 60));
                return false;
            }
            var reelMediaId = await PublishReelAsync(item, content, media.Images, video, allowSlideshow: false, ct);
            if (reelMediaId is null)
            {
                item.IgPostStatus = "failed";
                return false;
            }

            var storyMediaId = await PublishStoryAsync(item, content, media.Images, ct);

            item.IgPostStatus   = "published";
            item.ErrorMessage   = null;
            item.IgReelMediaId  = reelMediaId;
            item.IgStoryMediaId = storyMediaId;
            item.IgPostedAt     = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            item.IgPostStatus = "failed";
            item.ErrorMessage = ex.Message[..Math.Min(ex.Message.Length, 500)];
            logger.LogError(ex, "AnimeNews: unexpected error publishing {Title}", Truncate(item.Title, 60));
            return false;
        }
        finally
        {
            // PublishReelAsync ya los borra; esto cubre las salidas por excepción
            // antes de llegar ahí. CleanUp sobre una ruta ya borrada no hace nada.
            if (video?.ClipPath is not null) TrailerDownloadService.CleanUp(video.ClipPath);
            if (video?.Candidate?.SubtitlesPath is not null)
                TrailerDownloadService.CleanUp(video.Candidate.SubtitlesPath);
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// ¿El texto de un anuncio japonés salió de la IA y quedó todo en español?
    /// Público estático para tests.
    /// </summary>
    public static bool IsPublishableTranslation(NewsContent content) =>
        content.FromAi
        && !new[] { content.Headline, content.Hook, content.Lede, content.Resumen, content.Cuando, content.Donde, content.Caption }
            .Concat(content.KeyPoints).Concat(content.Hashtags)
            .Any(OfficialChannels.HasJapanese);

    // ── Selección del batch (la más relevante primero si la corrida publica reel) ──

    private async Task<IReadOnlyList<AnimeNewsItem>> SelectBatchAsync(
        IReadOnlyList<AnimeNewsItem> items, CancellationToken ct)
    {
        if (newsSettings.IsPostRun)
        {
            // Corrida de carrusel común (sin video): las noticias que anuncian
            // material audiovisual (tráiler/opening/corto) se POSTERGAN para que
            // les toque un slot de reel — una noticia de opening publicada como
            // carrusel promete un video que el post no puede mostrar (pasó en
            // prod, jul-2026). Si el pool solo tiene audiovisuales, salen igual.
            return items
                .OrderBy(i => HasAudiovisualSignal(i.Title) ? 1 : 0)
                .Take(newsSettings.MaxPerRun)
                .ToList();
        }

        if (items.Count <= 1 || !igSettings.NewsReelEnabled)
            return items.Take(newsSettings.MaxPerRun).ToList();

        bool reelAvailable;
        if (newsSettings.IsReelRun)
        {
            // Corrida de reel del cron: el horario ya espacia los reels, no hay dedup.
            reelAvailable = true;
        }
        else
        {
            try
            {
                reelAvailable = !await db.AnimeNewsItems.AnyAsync(
                    n => n.IgReelMediaId != null && n.IgPostedAt >= DateTime.UtcNow.AddHours(-24), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Ante un fallo de DB, no arriesgar un 2do reel del día
                logger.LogWarning(ex, "AnimeNews: dedup query falló — asumo reel ya publicado hoy");
                reelAvailable = false;
            }
        }

        if (!reelAvailable)
            return items.Take(newsSettings.MaxPerRun).ToList();

        var best = (await PickMostRelevantAsync(items, ct)).Best ?? items[0];
        logger.LogInformation("AnimeNews: noticia del día para el reel → \"{Title}\"", Truncate(best.Title, 80));

        return items
            .OrderByDescending(i => ReferenceEquals(i, best) ? 1 : 0)
            .ThenByDescending(i => i.PublishedAt)
            .Take(newsSettings.MaxPerRun)
            .ToList();
    }

    /// <summary>
    /// Gemini elige la noticia más relevante del pool y, en la misma llamada,
    /// marca las ajenas al anime. Fallback heurístico por keywords para las dos
    /// cosas. Si TODO el pool es ajeno, Best es igual la de mayor score. También
    /// marca las que cuentan un anuncio ya publicado: el mismo tráiler llega
    /// primero por el canal oficial y horas después por la nota en español.
    /// Best es null solo en una express, donde sin una elegida no se publica.
    /// </summary>
    private async Task<(AnimeNewsItem? Best, IReadOnlyList<AnimeNewsItem> OffTopic, IReadOnlyList<AnimeNewsItem> Repeated)>
        PickMostRelevantAsync(IReadOnlyList<AnimeNewsItem> items, CancellationToken ct)
    {
        int? chosen = null;
        IReadOnlySet<int> flagged = new HashSet<int>();
        IReadOnlySet<int> repeatedIdx = new HashSet<int>();
        if (!string.IsNullOrWhiteSpace(aiSettings.ApiKey))
        {
            try
            {
                var examples = await BuildPastPerformanceExamplesAsync(ct);
                var published = PublishedTitlesPrompt(await RecentReelTitlesAsync(ct));
                var response = await gemini.GenerateAsync(
                    SelectionPrompt(examples, published, newsSettings.IsExpressRun),
                    SelectionList(items), useWebSearch: false, ct);

                (chosen, flagged) = ParseSelection(response, items.Count);
                if (published.Length > 0) repeatedIdx = ParseIndexList(response, "repetidas", items.Count);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "AnimeNews: ranking por IA falló — heurística");
            }
        }

        // Los canales oficiales suben solo anime, y con el título en japonés la
        // regla por palabras no reconoce la obra.
        var offTopic = items
            .Where((n, i) => !OfficialChannels.IsOfficialSource(n.SourceKey)
                             && IsOffTopic(n.Title, n.Summary, flaggedByAi: flagged.Contains(i)))
            .ToList();
        // La elegida nunca es repetida: si la IA se contradice, vale la elección.
        var repeated = items
            .Where((n, i) => repeatedIdx.Contains(i) && i != chosen && !offTopic.Contains(n))
            .ToList();
        if (chosen is { } c && !offTopic.Contains(items[c])) return (items[c], offTopic, repeated);
        if (newsSettings.IsExpressRun) return (null, offTopic, repeated);

        // Heurística: mayor score gana; empate → la más nueva (orden de entrada)
        var pool = items.Except(offTopic).Except(repeated).ToList();
        return ((pool.Count > 0 ? pool : items)
            .OrderByDescending(n => HeuristicNewsScore($"{n.Title} {n.Summary}")).First(), offTopic, repeated);
    }

    /// <summary>La lista numerada que ve el selector. Público para poder probarla sin publicar.</summary>
    public static string SelectionList(IReadOnlyList<AnimeNewsItem> items) =>
        string.Join("\n", items.Select((n, i) =>
            $"{i}: " + (OfficialChannels.IsOfficialSource(n.SourceKey) ? "[VIDEO OFICIAL] " : "") + n.Title +
            (string.IsNullOrWhiteSpace(n.Summary) ? "" : $" — {Truncate(n.Summary!, 120)}")));

    /// <summary>Instrucciones del selector. Público para poder probarlas sin publicar.</summary>
    public static string SelectionPrompt(string examples, string published, bool express) =>
        // Las prioridades salen de lo MEDIDO (docs/instagram-playbook.md
        // §12 y §13), no de la intuición. En nov-2026 la música pasó al
        // primer lugar por tres virales (Kyary Pamyu Pamyu 240k views,
        // Cyberpunk Edgerunners 2 93k, Rascal Does Not Dream 43k). El
        // corte de dic-2026 mostró que eran la excepción: los videos
        // musicales hicieron 396 de mediana contra 940 de los anuncios
        // de anime, y después del cambio ninguno de 12 pasó las 3.000.
        // Los tres virales tenían artista u obra conocida: esa es la
        // condición que quedó. "Nicho = techo bajo" sigue sin
        // sostenerse: Date A Live (17k) o Tensura (7k) le ganaron a "El
        // anime de ONE PIECE regresará en 2027" (17 views).
        "Sos el editor jefe de un medio de anime en español para LATAM. De la lista, elegí LA noticia " +
        "con más potencial de EXPLOTAR en un reel de Instagram (no la más correcta editorialmente). " +
        "REGLA DURA, antes que cualquier otra cosa: la noticia TIENE que ser de ANIME o MANGA. " +
        "Un análisis o reseña de videojuego, una nota de cine o series occidentales, juegos de mesa, " +
        "LEGO, Star Trek, GTA o cualquier cosa que solo MENCIONE una marca grande NO sirve — " +
        "descartala aunque sea lo único del pool con una marca conocida. " +
        "Después de ese filtro, priorizá en este orden: " +
        "1) ANUNCIOS CON FECHA O MATERIAL de obras con fandom: fecha de estreno confirmada, nueva " +
        "temporada, película, spinoff, tráiler nuevo. Vale para obras medianas con fans fieles (Date A " +
        "Live, Tensura, Los diarios de la boticaria, Fate, Rascal Does Not Dream) tanto como para las " +
        "gigantes: ser One Piece o Pokémon NO alcanza si la noticia no trae fecha ni material. " +
        "2) MÚSICA con video oficial (video musical, opening o ending), SOLO si el artista es muy " +
        "conocido fuera de Japón (Ado, YOASOBI, Kyary Pamyu Pamyu) o la obra es muy popular. El video " +
        "musical de un artista poco conocido para una obra poco conocida tiene techo bajo. " +
        "3) CRUCES: una obra de anime que SE UNE a una audiencia masiva de afuera (Free Fire, Fortnite, " +
        "Star Wars, música pop global). El cruce es que la obra de anime se una a eso, no que la marca " +
        "exista. " +
        "4) Noticias de peso real: fallecimientos de figuras grandes, polémicas fuertes, aniversarios " +
        "o hitos de franquicias y estudios grandes. " +
        "Techo bajo, elegilas solo si no hay nada de lo anterior: una imagen promocional suelta sin " +
        "fecha, lanzamientos o reservas de videojuegos, taquilla japonesa, merchandising, cartas o " +
        "colecciones, eventos locales. " +
        "La audiencia es LATAM: una noticia marcada como de otra región (ej. un titular que " +
        "arranca con \"[España]\") o un evento local de un solo país tiene techo casi nulo. " +
        "A igual peso, preferí la que tenga material audiovisual oficial (tráiler, teaser, PV, " +
        "opening/ending, video musical, corto): el reel incrusta ese video y sin video no se publica. " +
        examples +
        "Además, en \"fuera_de_tema\" listá los números de TODAS las noticias que no son de anime " +
        "ni manga: videojuegos originales, cine o series occidentales, tecnología, promociones de " +
        "empresas. NO son fuera de tema: anime basado en un juego, live-action o teatro de un manga, " +
        "música de un anime, seiyuus, ni juegos basados en un anime. Ante la duda, no la listes. " +
        "Las marcadas [VIDEO OFICIAL] las acaba de subir un canal oficial japonés, con el título original: " +
        "traen el video asegurado y todavía casi nadie las contó en español. A igual peso, preferí esas; " +
        "si no reconocés la obra, contala como poco conocida. " +
        published +
        (express
            ? "Esta es una corrida EXTRA: si ninguna es un anuncio fuerte de una obra con fandom real en " +
              "Latinoamérica, no se publica nada y \"index\" va en null. "
            : "") +
        "Respondé SOLO un JSON: {\"index\": <número de la lista>, \"fuera_de_tema\": [<números>], " +
        "\"repetidas\": [<números>]}";

    /// <summary>Los reels de los últimos días, para que el selector reconozca un anuncio ya contado.</summary>
    private async Task<IReadOnlyList<string>> RecentReelTitlesAsync(CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-5);
        return await db.AnimeNewsItems
            .Where(n => n.IgReelMediaId != null && n.IgPostedAt >= since)
            .OrderByDescending(n => n.IgPostedAt)
            .Select(n => n.Title)
            .Take(25)
            .ToListAsync(ct);
    }

    public static string PublishedTitlesPrompt(IReadOnlyList<string> titles) =>
        titles.Count == 0
            ? string.Empty
            : "\nYa publicamos estos anuncios (algunos con el título en japonés):\n" +
              string.Concat(titles.Select(t => $"- {Truncate(t, 100)}\n")) +
              "En \"repetidas\" listá los números de las noticias que cuentan EL MISMO anuncio que uno de esos, y no " +
              "elijas ninguna. Otra novedad de la misma obra (un tráiler nuevo, otra fecha) NO es repetida. Ante la " +
              "duda, no la listes.\n";

    /// <summary>
    /// Lee la respuesta del selector. Los índices fuera de rango se ignoran y
    /// "fuera_de_tema" es opcional: si el modelo no lo manda, la elección sirve
    /// igual. Público estático para tests.
    /// </summary>
    public static (int? Index, IReadOnlySet<int> OffTopic) ParseSelection(string response, int count)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(response);
        // Con todo el pool ajeno el modelo puede mandar "index": null: la lista
        // de descartadas sirve igual.
        var idx = -1;
        if (doc.RootElement.TryGetProperty("index", out var chosen)
            && chosen.ValueKind == System.Text.Json.JsonValueKind.Number
            && !chosen.TryGetInt32(out idx))
            idx = -1;
        return (idx >= 0 && idx < count ? idx : null, ParseIndexList(response, "fuera_de_tema", count));
    }

    /// <summary>Una lista de índices de la respuesta del selector; vacía si falta. Público estático para tests.</summary>
    public static IReadOnlySet<int> ParseIndexList(string response, string property, int count)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(response);
        var found = new HashSet<int>();
        if (doc.RootElement.TryGetProperty(property, out var list)
            && list.ValueKind == System.Text.Json.JsonValueKind.Array)
            foreach (var e in list.EnumerateArray())
                if (e.ValueKind == System.Text.Json.JsonValueKind.Number
                    && e.TryGetInt32(out var i) && i >= 0 && i < count)
                    found.Add(i);
        return found;
    }

    /// <summary>
    /// ¿La noticia es ajena al anime? Un titular que nombra anime, manga o una
    /// franquicia conocida nunca se descarta, aunque la IA la marque. Sin la IA
    /// (503, sin cuota) decide una regla corta y conservadora: es de videojuegos
    /// y ni el titular ni el cuerpo mencionan el mundo del anime.
    /// Público estático para tests.
    /// </summary>
    public static bool IsOffTopic(string title, string? summary, bool flaggedByAi)
    {
        var t = TrailerDownloadService.Normalize(title);
        if (NamesAnime(t)) return false;
        if (flaggedByAi) return true;
        return VideogameWords.Any(t.Contains)
               && !NamesAnime(TrailerDownloadService.Normalize(summary ?? string.Empty));
    }

    // Más estricto que MentionsAnimeWorld: sin los verbos de cruce, porque
    // "Fortnite anuncia una colaboración con Marvel" no tiene nada de anime.
    private static bool NamesAnime(string normalizedText) =>
        AnimeWorldWords.Any(normalizedText.Contains) || BigFranchises.Any(normalizedText.Contains);

    // Sin "steam": matchea "Nobita's Steam-Powered Time Machine" (Doraemon).
    private static readonly string[] VideogameWords =
    [
        "videojuego", "gameplay", "playstation", "ps5", "xbox", "nintendo", "switch 2",
        "fortnite", "call of duty", "elden ring", "consolas", "juego de pc",
    ];

    /// <summary>
    /// Score de relevancia por keywords cuando no hay IA. Importa más de lo que
    /// parece: es lo que corre cada vez que Gemini devuelve 429, que con el
    /// grounding prendido es seguido.
    /// Público para tests.
    /// </summary>
    public static int HeuristicNewsScore(string text)
    {
        var t = TrailerDownloadService.Normalize(text);

        // CRUCES con audiencias masivas de afuera del anime: el peso más alto de
        // la tabla, y hasta sep-2026 no existía ni una de estas palabras acá. Los
        // dos picos históricos de la cuenta son de este tipo — Free Fire × anime
        // (35.192 views) y The Ninth Jedi de Star Wars (27.622) —, o sea que la
        // heurística les daba 0 mientras eran lo mejor que publicamos.
        //
        // Vale 8 y no 5 a propósito: un crossover TIENE que ganarle a un anuncio
        // completo de una obra de nicho (estreno + adaptación = 6). Con 5,
        // "Star Wars: The Ninth Jedi presenta su serie anime" —sin palabras de
        // anuncio en el titular— perdía 5 a 6 contra "una novela ligera poco
        // conocida confirma adaptación al anime". Exactamente la inversión que
        // este cambio venía a arreglar.
        //
        // PERO solo si la noticia además está EN el mundo del anime. La marca
        // sola no alcanza: el feed de Crunchyroll trae reseñas de videojuegos, y
        // "ANÁLISIS – Marvel's Wolverine" se llevó los 8 puntos y salió publicado
        // el 10-sep-2026 (run 34493207860) — una nota de un juego, sin nada de
        // anime. El cruce que nos interesa es "una obra de anime SE UNE a esa
        // franquicia", no "esa franquicia existe".
        //
        // Suma una sola vez (Any, no Count): con Count, "Free Fire anuncia una
        // colaboración con…" juntaba 16 por dos palabras de la lista.
        var score = MentionsAnimeWorld(t) && CrossoverWords.Any(t.Contains) ? 8 : 0;

        // MÚSICA (video musical, opening, ending) y cortos: suma como UN anuncio
        // más. Entre nov y dic-2026 valía 12, el peso más alto de la tabla, por
        // tres virales; medido después, rindió menos de la mitad que un anuncio
        // de anime (§13). Distinguir a un artista conocido es tarea de la IA:
        // esta heurística no puede.
        //
        // El gate sigue: sin él, un videoclip de pop o de GTA sumaría puntos. "Kyary
        // Pamyu Pamyu comparte el video musical del ending de Pan Dorobo" no
        // dice anime; lo que la ancla es el "ending".
        var hasOpeningEnding = OpeningEndingWords.Any(t.Contains);
        if (hasOpeningEnding || (MentionsAnimeWorld(t) && MusicVideoWords.Any(t.Contains))) score += 3;

        // Reseñas y análisis: techo de audiencia bajísimo y, en el feed de
        // Crunchyroll, casi siempre de videojuegos. Penalización explícita para
        // que no ganen por acumulación de otras palabras.
        if (ReviewWords.Any(t.Contains)) score -= 6;

        // Noticias marcadas como de OTRA región. El feed en español de
        // Crunchyroll prefija los items regionales, y la cuenta apunta a toda
        // LATAM: "[España] Studio Ghibli protagoniza una actividad del programa
        // Toma la palabra" es un evento de TV española que no le interesa a
        // nadie en México ni en Argentina — pero pasaba el gate de anime por
        // nombrar a Ghibli y salió publicado el 10-sep-2026 (run 34496989827).
        // Penalización, no exclusión: un "[España] Crunchyroll anuncia..." puede
        // ser relevante igual si el resto del titular pesa.
        if (OtherRegionTags.Any(t.Contains)) score -= 6;

        // Anuncios grandes / lanzamientos
        score += new[] { "estreno", "estrena", "trailer", "temporada", "pelicula",
                         "confirmado", "confirma", "anuncia", "live-action", "live action", "adaptacion" }
            .Count(t.Contains) * 3;
        // Noticias de peso (luto / polémicas fuertes)
        score += new[] { "fallec", "muere", "murio", "homenaje", "demanda", "cancel" }
            .Count(t.Contains) * 3;
        // Franquicias enormes / títulos top del momento: empujón extra
        score += BigFranchises.Count(t.Contains) * 2;
        // Techo bajo medido (§12): lanzamientos de videojuegos, taquilla,
        // merchandising. "JCC Pokémon Pocket…" (169 views), "Taquilla japonesa:
        // Chiikawa…" (177), "Hoy se estrenó ONE PIECE: Grand Gourmet en Switch"
        // (177) — franquicia grande, techo chico.
        if (LowCeilingWords.Any(t.Contains)) score -= 4;
        // Menores
        score += new[] { "colaboracion", "evento", "figura", "manga" }
            .Count(t.Contains);

        return score;
    }

    // Se comparan contra texto ya normalizado (minúsculas SIN diacríticos): las
    // entradas van sin tildes a propósito, igual que en HeuristicVideoQuery.
    //
    // NO están "netflix" ni "disney", aunque sean marcas enormes: en las noticias
    // de anime aparecen casi siempre como DISTRIBUIDOR ("llega a Netflix"), que
    // no es un cruce de audiencias — es dónde se ve. Meterlas le daría 8 puntos
    // a cualquier noticia rutinaria de licencias.
    private static readonly string[] CrossoverWords =
    [
        // Videojuegos
        "free fire", "fortnite", "roblox", "genshin", "league of legends", "minecraft",
        "call of duty", "valorant", "honkai", "pubg", "among us", "overwatch", "brawl stars",
        "clash royale", "mobile legends", "final fantasy", "street fighter", "tekken",
        // Franquicias occidentales
        "star wars", "marvel", "spider-man", "spiderman", "batman", "lego",
        "harry potter", "el senor de los anillos", "transformers", "jurassic",
        // Señales genéricas de cruce
        "crossover", "colaboracion con", "se une a", "x anime", "anime x",
    ];

    /// <summary>
    /// ¿El titular está EN el mundo del anime? Es el gate que le falta a la
    /// marca sola: sin esto, cualquier nota que nombre a Marvel o a Fortnite se
    /// lleva el bonus de crossover, incluida una reseña de videojuego (caso real
    /// "ANÁLISIS – Marvel's Wolverine", publicado el 10-sep-2026).
    ///
    /// Alcanza con la palabra anime/manga, con el nombre de una franquicia
    /// conocida, o con un verbo de cruce — porque "Free Fire anuncia una
    /// colaboración con Attack on Titan" no dice "anime" en ningún lado y
    /// obviamente sí es el cruce que buscamos. Público estático para tests.
    /// </summary>
    public static bool MentionsAnimeWorld(string normalizedText) =>
        AnimeWorldWords.Any(normalizedText.Contains)
        || BigFranchises.Any(normalizedText.Contains)
        || CrossoverVerbs.Any(normalizedText.Contains);

    private static readonly string[] AnimeWorldWords =
        ["anime", "manga", "manhwa", "otaku", "seiyuu", "mangaka", "studio ghibli", "shonen", "shounen"];

    private static readonly string[] CrossoverVerbs =
        ["crossover", "colaboracion con", "se une a", "colabora con"];

    // Las mismas franquicias que puntúan abajo, extraídas para poder reusarlas
    // como señal de contexto.
    private static readonly string[] BigFranchises =
    [
        "one piece", "naruto", "dragon ball", "jujutsu", "chainsaw", "attack on titan",
        "shingeki", "demon slayer", "kimetsu", "ghibli", "evangelion",
        "black clover", "spy x family", "spy family", "frieren", "solo leveling",
        "dandadan", "blue lock", "my hero", "boku no hero", "bleach", "re:zero",
        "mushoku tensei", "witch hat", "sword art", "tokyo revengers", "oshi no ko",
        "pokemon", "sailor moon", "death note", "hunter x hunter", "fullmetal",
        // Obras medianas con fandom fiel que YA probaron rendir en esta cuenta
        // (§12): ninguna estaba en la lista y varias le ganaron a One Piece.
        "date a live", "tensura", "reincarnated as a slime", "rascal does not dream",
        "made in abyss", "edgerunners", "apothecary", "boticaria", "fate/",
    ];

    // Video musical oficial. Texto
    // normalizado, así que "vídeo musical" ya llega como "video musical".
    private static readonly string[] MusicVideoWords =
        ["video musical", "videoclip", "video clip", "music video", "tema musical"];

    private static readonly string[] OpeningEndingWords =
        ["opening", "ending", "corto animado"];

    // Techo bajo medido aunque la franquicia sea enorme. Sin plataformas de
    // juego ("switch", "steam"): "Attack on Titan 3 abre sus reservas en
    // Nintendo Switch 2" hizo 2.522, así que la plataforma sola no predice nada.
    private static readonly string[] LowCeilingWords =
        ["taquilla", "jcc", "tcg", "juego de cartas", "merchandising", "tapas de alcantarilla"];

    // Reseñas/análisis: techo bajo, y en el feed de Crunchyroll casi siempre de
    // videojuegos, no de anime.
    private static readonly string[] ReviewWords =
        ["analisis", "resena", "review", "impresiones", "critica"];

    // Prefijos de región del feed en español de Crunchyroll. La cuenta es para
    // toda LATAM, así que un evento local español tiene techo casi nulo.
    private static readonly string[] OtherRegionTags =
        ["[espana]", "[esp]", "(espana)"];

    /// <summary>
    /// Few-shot con NUESTROS resultados medidos: los titulares que más y menos
    /// alcance hicieron. El modelo tiene una intuición genérica de "viral"; esto
    /// la ancla en lo que realmente funcionó en ESTA cuenta.
    ///
    /// Depende de que <c>--insights-sync</c> haya poblado <c>ig_reel_views</c>.
    /// Sin datos todavía (o si la query falla) devuelve string vacío y el prompt
    /// sigue funcionando igual — nunca puede tumbar la selección del día.
    /// </summary>
    private const int MinFewShotAgeDays = 7;
    private const int FewShotWindowDays = 60;
    private const int MinFewShotViews = 50;
    private const int FewShotExamples = 6;

    private async Task<string> BuildPastPerformanceExamplesAsync(CancellationToken ct)
    {
        try
        {
            // Tres filtros que faltaban, todos vistos en el corte de nov-2026 (§12):
            // - MADUROS (≥7 días): un reel de ayer todavía está sumando views y
            //   se colaba entre "los que no levantaron".
            // - VENTANA de 60 días: sin ella el top era el mismo para siempre y
            //   el modelo nunca veía qué está funcionando AHORA.
            // - PISO de 50 views: los reels con 1-30 views son fallos de
            //   distribución o de sync, no noticias flojas. Como "peores", le
            //   enseñaban al modelo que "Kingdom Hearts llegó a Fortnite" (8) o
            //   "El anime de ONE PIECE regresará en 2027" (17) eran temas
            //   muertos, por razones que no tenían nada que ver con el tema.
            var now = DateTime.UtcNow;
            var maturedBefore = now.AddDays(-MinFewShotAgeDays);
            var windowStart = now.AddDays(-FewShotWindowDays);
            var measured = db.AnimeNewsItems
                .Where(n => n.IgReelViews != null && n.IgReelViews >= MinFewShotViews
                            && n.IgPostedAt != null
                            && n.IgPostedAt <= maturedBefore && n.IgPostedAt >= windowStart)
                .Select(n => new
                {
                    n.Title,
                    Views = n.IgReelViews!.Value,
                    // Shares + guardados: lo que reparte el reel. En el export de
                    // nov-2026, Spearman contra views 0,88 y 0,91 — más que el
                    // watch time (0,76). Ordenar por esto premia lo que la gente
                    // pasa y guarda, no lo que el algoritmo empujó una vez.
                    Spread = (n.IgReelShares ?? 0) + (n.IgReelSaved ?? 0),
                });

            // Con pocos reels medidos los extremos son ruido, no señal — y con
            // menos de 2×N el mismo reel saldría como "mejor" y como "peor".
            if (await measured.CountAsync(ct) < Math.Max(10, 2 * FewShotExamples)) return string.Empty;

            // Dos queries y no una: recortar a los 60 mejores y después dar
            // vuelta la lista NO da los peores, da el fondo del top-60. Con ~7
            // reels/día eso se rompe a los ~9 días y el prompt le empieza a
            // mostrar al modelo cinco posts decentes rotulados como fracasos.
            var best = await measured
                .OrderByDescending(x => x.Spread).ThenByDescending(x => x.Views)
                .Take(FewShotExamples).ToListAsync(ct);
            var worst = await measured
                .OrderBy(x => x.Spread).ThenBy(x => x.Views)
                .Take(FewShotExamples).ToListAsync(ct);

            var sb = new StringBuilder();
            sb.Append($"\nPara calibrar, estos son resultados REALES de esta cuenta (últimos {FewShotWindowDays} días). ");
            sb.Append("Los que la gente más compartió y guardó:\n");
            foreach (var b in best) sb.Append($"- {Truncate(b.Title, 90)} ({b.Views} views, {b.Spread} shares+guardados)\n");
            sb.Append("Los que no levantaron:\n");
            foreach (var w in worst) sb.Append($"- {Truncate(w.Title, 90)} ({w.Views} views, {w.Spread} shares+guardados)\n");
            sb.Append("Elegí en la dirección de los primeros.\n");
            return sb.ToString();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "AnimeNews: no se pudieron leer resultados pasados para el few-shot");
            return string.Empty;
        }
    }

    private async Task PublishItemAsync(AnimeNewsItem item, CancellationToken ct)
    {
        try
        {
            // Gather all usable article media (cover + in-body images + trailer).
            var (images, videoUrls, tweetUrl) = await GatherMediaAsync(item, ct);

            // Guarantee every post has a real image — never publish a text-only/flat poster.
            // Checked BEFORE the rewrite so we don't spend a Gemini call on an unpostable item.
            if (!await imageService.HasDecodableImageAsync(images, ct))
            {
                item.IgPostStatus = "skipped";
                item.ErrorMessage = "No decodable image";
                logger.LogWarning("AnimeNews: skipping \"{Title}\" — no usable image could be downloaded",
                    Truncate(item.Title, 60));
                return;
            }

            // Turn the raw item into finished, original content (AI rewrite, or clean fallback).
            var content = await rewriter.RewriteAsync(item, ct);

            // ── Reel PRIMERO ──────────────────────────────────────────────
            // Si esta noticia gana el reel, NO se publica además el carrusel:
            // el reel (share_to_feed=true) ya la muestra en el feed con las
            // mismas slides animadas — dos posts de la misma noticia es spam.
            // En corridas "reel" del cron se publica directo (el horario ya
            // espacia); en corridas "post" no se intenta; sin formato rige el
            // dedup original de máx. 1 reel por 24 h.
            string? reelMediaId = null;
            if (igSettings.NewsReelEnabled && !newsSettings.IsPostRun)
            {
                if (newsSettings.IsReelRun)
                {
                    reelMediaId = await PublishReelWithAnyVideoAsync(item, content, images, videoUrls, tweetUrl, ct);
                }
                else
                {
                    try
                    {
                        var reelRecently = await db.AnimeNewsItems.AnyAsync(
                            n => n.IgReelMediaId != null && n.IgPostedAt >= DateTime.UtcNow.AddHours(-24), ct);
                        if (!reelRecently)
                            reelMediaId = await PublishReelWithAnyVideoAsync(item, content, images, videoUrls, tweetUrl, ct);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "AnimeNews: reel dedup check failed — skipping reel this run");
                    }
                }
            }

            // ── Feed (carousel: cover + content slides + closing CTA) ──
            // Solo si el reel NO salió — si falló, el carrusel es el respaldo.
            string? feedMediaId = null;
            if (reelMediaId is null)
            try
            {
                var slides  = await imageService.GenerateCarouselSlidesAsync(
                    item, content, images, newsSettings.MaxContentSlides, ct);
                var caption = BuildCaption(content);

                if (slides.Count == 1)
                {
                    // No body text → single-image post (carousels require ≥ 2 items)
                    var url         = await api.UploadImageAsync(slides[0], SlideFileName(item, 0), ct);
                    var containerId = await api.CreateSingleImageContainerAsync(url, caption, ct);
                    await api.WaitForContainerReadyAsync(containerId, ct);
                    feedMediaId = await api.PublishContainerAsync(containerId, ct);
                }
                else
                {
                    // Upload each slide, create a child container, wait for FINISHED, then carousel
                    var childIds = new List<string>(slides.Count);
                    for (var i = 0; i < slides.Count; i++)
                    {
                        var url    = await api.UploadImageAsync(slides[i], SlideFileName(item, i), ct);
                        var itemId = await api.CreateCarouselItemContainerAsync(url, ct);
                        await api.WaitForContainerReadyAsync(itemId, ct);
                        childIds.Add(itemId);
                    }
                    var carouselId = await api.CreateCarouselContainerAsync(childIds, caption, ct);
                    await api.WaitForContainerReadyAsync(carouselId, ct);
                    feedMediaId = await api.PublishContainerAsync(carouselId, ct);
                }

                logger.LogInformation(
                    "AnimeNews: published {Kind} for [{Source}] {Title} → {MediaId}",
                    slides.Count == 1 ? "post" : $"carousel ({slides.Count} slides)",
                    item.SourceKey, Truncate(item.Title, 60), feedMediaId);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex,
                    "AnimeNews: failed to publish feed for {Title}", Truncate(item.Title, 60));
            }

            // ── Story ─────────────────────────────────────────────────────
            var storyMediaId = await PublishStoryAsync(item, content, images, ct);

            // Mark as published (even if only one of the formats succeeded)
            var anyPublished = feedMediaId is not null || storyMediaId is not null || reelMediaId is not null;
            item.IgPostStatus    = anyPublished ? "published" : "failed";
            item.IgFeedMediaId   = feedMediaId;
            item.IgStoryMediaId  = storyMediaId;
            item.IgReelMediaId   = reelMediaId;
            item.IgPostedAt      = anyPublished ? DateTime.UtcNow : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            item.IgPostStatus   = "failed";
            item.ErrorMessage   = ex.Message[..Math.Min(ex.Message.Length, 500)];
            logger.LogError(ex, "AnimeNews: unexpected error publishing {Title}", Truncate(item.Title, 60));
        }
        finally
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>Story con link al sitio. Best-effort: null si falla.</summary>
    private async Task<string?> PublishStoryAsync(
        AnimeNewsItem item, NewsContent content, IReadOnlyList<string> images, CancellationToken ct)
    {
        try
        {
            var storyBytes = await imageService.GenerateStoryAsync(item, content, images, ct);
            var storyFile  = $"news-{item.SourceKey}-{item.Id.ToString("N")[..8]}-story.jpg";
            var storyUrl    = await api.UploadImageAsync(storyBytes, storyFile, ct);
            // Link sticker points to OUR site (not the source article) — drives traffic to us.
            var storyContainerId = await api.CreateStoryContainerAsync(storyUrl, igSettings.SiteUrl, ct);
            await api.WaitForContainerReadyAsync(storyContainerId, ct);
            var storyMediaId = await api.PublishContainerAsync(storyContainerId, ct);

            logger.LogInformation(
                "AnimeNews: published story for [{Source}] {Title} → {MediaId}",
                item.SourceKey, Truncate(item.Title, 60), storyMediaId);
            return storyMediaId;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "AnimeNews: failed to publish story for {Title}", Truncate(item.Title, 60));
            return null;
        }
    }

    // ── Video de la noticia ───────────────────────────────────────────────────

    /// <summary>
    /// Clip bajado listo para el render (o nada). <see cref="CandidatesFound"/>
    /// cuenta los videos que existían aunque no se hayan podido bajar: distingue
    /// "esta noticia no tiene video" de "YouTube nos bloqueó la descarga".
    /// </summary>
    private sealed record VideoAcquisition(TrailerCandidate? Candidate, string? ClipPath, int CandidatesFound);

    /// <summary>
    /// Escalera del video de la noticia, de más a menos confiable:
    ///   1. Lo EMBEBIDO en el artículo (YouTube y post de X): lo eligió la
    ///      redacción de la fuente para ESA noticia, así que la relevancia ya
    ///      está dada y no se le exige idioma. En Crunchyroll —la fuente de 3
    ///      de cada 4 reels— viene en 48 de cada 50 notas.
    ///   2. Búsqueda en YouTube (la IA decide si la noticia amerita video y de
    ///      qué tipo): solo videos del último mes, de canales verificados u
    ///      oficiales.
    ///   3. El post oficial de X que encuentre la IA con grounding.
    /// Devuelve el primer clip que se pudo bajar.
    /// </summary>
    private async Task<VideoAcquisition> AcquireVideoAsync(
        AnimeNewsItem item, IReadOnlyList<string> embeddedVideoUrls, string? articleTweetUrl, CancellationToken ct)
    {
        var found = 0;

        // Mismo tráiler que un reel reciente: es la misma noticia contada por
        // otra fuente. Si TODO lo embebido ya salió no se busca otro video: la
        // búsqueda traería uno viejo o de otra cosa.
        var freshUrls = embeddedVideoUrls.Where(u => !IsUsedVideo(u)).ToList();
        var freshTweet = articleTweetUrl is not null && IsUsedVideo(articleTweetUrl) ? null : articleTweetUrl;
        var hadEmbedded = embeddedVideoUrls.Count > 0 || articleTweetUrl is not null;
        if (hadEmbedded && freshUrls.Count == 0 && freshTweet is null)
        {
            logger.LogInformation("AnimeNews: \"{Title}\" repite el video de un reel reciente — se descarta",
                Truncate(item.Title, 60));
            return new VideoAcquisition(null, null, 0);
        }
        embeddedVideoUrls = freshUrls;
        articleTweetUrl = freshTweet;

        if (OfficialChannels.IsOfficialSource(item.SourceKey))
            return await AcquireOfficialVideoAsync(item, ct);

        // ── 1. Embebidos del artículo ─────────────────────────────────────
        var embedded = new List<TrailerCandidate>();
        foreach (var url in embeddedVideoUrls)
        {
            var c = await trailerService.ValidateAsync(url, requireSpanish: false, trustProvenance: true, ct: ct);
            if (c is not null) embedded.Add(c);
        }
        // Subtítulos es manuales, si el PV los tiene: solo para el primero
        // (cada consulta es una llamada más a YouTube).
        if (embedded.Count > 0 && TrailerDownloadService.IsYouTube(embedded[0].Url))
        {
            var subs = await trailerService.DownloadSpanishSubtitlesAsync(embedded[0].Url, ct);
            if (subs is not null) embedded[0] = embedded[0] with { SubtitlesPath = subs };
        }
        if (articleTweetUrl is not null && igSettings.TweetVideoFallback)
        {
            var tweet = await trailerService.ValidateOfficialPostAsync(
                articleTweetUrl, TrailerDownloadService.SubjectFromTitle(item.Title),
                requireTrustSignal: false, ct);
            if (tweet is not null) embedded.Add(tweet);
        }
        if (embedded.Count > 0)
        {
            found += embedded.Count;
            logger.LogInformation("AnimeNews: {Count} video(s) embebido(s) en el artículo → {Urls}",
                embedded.Count, string.Join(", ", embedded.Select(c => c.Url)));
            var got = await DownloadFirstAsync(embedded, ct);
            if (got is not null)
                return new VideoAcquisition(got.Value.Candidate, got.Value.ClipPath, found);
        }

        // ── 2. Búsqueda en YouTube ────────────────────────────────────────
        var plan = igSettings.TrailerSearchEnabled ? await FindNewsVideoAsync(item, ct) : NewsVideoPlan.None;
        if (plan.Candidates.Any(c => IsUsedVideo(c.Url)))
            plan = plan with { Candidates = plan.Candidates.Where(c => !IsUsedVideo(c.Url)).ToList() };
        if (plan.Candidates.Count > 0)
        {
            found += plan.Candidates.Count;
            var got = await DownloadFirstAsync(plan.Candidates.Take(igSettings.MaxVideoCandidates).ToList(), ct);
            if (got is not null)
                return new VideoAcquisition(got.Value.Candidate, got.Value.ClipPath, found);
        }

        // ── 3. Post oficial de X buscado por la IA ────────────────────────
        // Corre siempre que la noticia AMERITE video, aunque YouTube no haya
        // dado candidato (hueco real 18-jul: el opening de Suis/Yorushika
        // existía y los respaldos ni corrieron).
        if (plan.WantsVideo && igSettings.TweetVideoFallback)
        {
            var tweet = await FindTweetVideoAsync(item, ct);
            if (tweet is not null && !IsUsedVideo(tweet.Url))
            {
                found++;
                var got = await DownloadFirstAsync([tweet], ct);
                if (got is not null)
                {
                    logger.LogInformation("AnimeNews: video del post oficial de X → {Url}", tweet.Url);
                    return new VideoAcquisition(got.Value.Candidate, got.Value.ClipPath, found);
                }
            }
        }

        // La noticia AMERITABA video (o traía uno embebido) y no se consiguió
        // nada. Va como Warning porque la corrida termina verde igual — sin esta
        // línea, "no salió video" no deja ninguna señal en los logs.
        if (plan.WantsVideo || found > 0)
            logger.LogWarning(
                "AnimeNews: REEL SIN VIDEO — {Kind} (query \"{Query}\"): {Found} video(s) encontrado(s), " +
                "ninguno bajó: \"{Title}\"",
                plan.Kind, plan.Query, found, Truncate(item.Title, 60));

        return new VideoAcquisition(null, null, found);
    }

    /// <summary>
    /// El video de un anuncio oficial ES la noticia: no se busca otro. De paso
    /// trae la descripción del canal, que es el material para la reescritura.
    /// Uno que YouTube no muestra (bloqueo, estreno sin emitir) cuenta como
    /// encontrado para que quede "pending" y se reintente.
    /// </summary>
    private async Task<VideoAcquisition> AcquireOfficialVideoAsync(AnimeNewsItem item, CancellationToken ct)
    {
        var official = await trailerService.ReadOfficialVideoAsync(item.ArticleUrl, ct);
        if (!official.Readable) return new VideoAcquisition(null, null, 1);
        if (official.Candidate is not { } candidate) return new VideoAcquisition(null, null, 0);

        if (official.Description is not null) item.Summary = official.Description;
        if (await trailerService.DownloadSpanishSubtitlesAsync(candidate.Url, ct) is { } subs)
            candidate = candidate with { SubtitlesPath = subs };

        var got = await DownloadFirstAsync([candidate], ct);
        return new VideoAcquisition(got?.Candidate, got?.ClipPath, 1);
    }

    /// <summary>Videos de los reels recientes, en formato <see cref="VideoKey"/>.</summary>
    private HashSet<string> usedVideos = [];

    private const int UsedVideoWindowDays = 45;

    private bool IsUsedVideo(string url) => usedVideos.Contains(VideoKey(url));

    private async Task<HashSet<string>> LoadUsedVideosAsync(CancellationToken ct)
    {
        try
        {
            var since = DateTime.UtcNow.AddDays(-UsedVideoWindowDays);
            return (await db.AnimeNewsItems
                    .Where(n => n.IgReelSourceVideo != null && n.IgPostedAt >= since)
                    .Select(n => n.IgReelSourceVideo!)
                    .ToListAsync(ct))
                .ToHashSet();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AnimeNews: no se pudieron leer los videos ya usados — puede repetirse un tráiler");
            return [];
        }
    }

    /// <summary>
    /// Identidad de un video sin importar cómo venga escrita la URL (watch,
    /// youtu.be, embed, shorts; x.com o twitter.com). Público estático para tests.
    /// </summary>
    public static string VideoKey(string url)
    {
        var yt = System.Text.RegularExpressions.Regex.Match(
            url, @"(?:[?&]v=|youtu\.be/|/embed/|/shorts/|/live/)([A-Za-z0-9_-]{11})(?![A-Za-z0-9_-])");
        if (yt.Success) return $"yt:{yt.Groups[1].Value}";
        var post = System.Text.RegularExpressions.Regex.Match(url, @"/status(?:es)?/(\d+)");
        return post.Success ? $"x:{post.Groups[1].Value}" : url.Trim();
    }

    /// <summary>
    /// Baja por la lista hasta que un candidato entre. Antes se probaba uno
    /// solo y si ese moría el reel salía sin video aunque hubiera alternativas
    /// buenas: el 24-ago-2026 la búsqueda de Tokyo Revengers devolvió 6
    /// tráilers válidos, el elegido comió el bot-check en sus dos intentos y
    /// los otros 5 ni se tocaron. Borra los subtítulos de los que no se usan.
    /// </summary>
    private async Task<(TrailerCandidate Candidate, string ClipPath)?> DownloadFirstAsync(
        IReadOnlyList<TrailerCandidate> candidates, CancellationToken ct)
    {
        (TrailerCandidate, string)? chosen = null;
        foreach (var option in candidates)
        {
            if (chosen is not null) break;
            var clip = await trailerService.DownloadAsync(option.Url, ct);
            if (clip is not null) chosen = (option, clip);
            else logger.LogInformation("AnimeNews: no se pudo bajar {Url} — probando el próximo candidato", option.Url);
        }

        foreach (var c in candidates)
            if (c.SubtitlesPath is not null && !ReferenceEquals(c, chosen?.Item1))
                TrailerDownloadService.CleanUp(c.SubtitlesPath);
        return chosen;
    }

    /// <summary>
    /// Camino SIN video obligatorio (Instagram__NewsRequireVideo=false o
    /// corridas manuales): busca el video y, si no hay, el reel sale como
    /// slideshow.
    /// </summary>
    private async Task<string?> PublishReelWithAnyVideoAsync(
        AnimeNewsItem item, NewsContent content, IReadOnlyList<string> images,
        IReadOnlyList<string> videoUrls, string? tweetUrl, CancellationToken ct)
    {
        var video = igSettings.TrailerReelEnabled
            ? await AcquireVideoAsync(item, videoUrls, tweetUrl, ct)
            : null;
        return await PublishReelAsync(item, content, images, video, allowSlideshow: true, ct);
    }

    // ── Reel de noticias (slideshow + música por IA) ─────────────────────────

    /// <summary>
    /// Publishes the news Reel as a SLIDESHOW: cover + puntos clave + CTA (las
    /// mismas escenas editoriales del carrusel, en 9:16) con Ken Burns alternado,
    /// crossfades y track según el mood. El cover 9:16 va como cover_url del
    /// reel — sin él, IG usaba el primer frame (negro por el fade-in) como
    /// miniatura del feed. Best-effort — un fallo acá degrada al carrusel.
    /// <paramref name="video"/>: el clip ya bajado (AcquireVideoAsync), o null.
    /// Con <paramref name="allowSlideshow"/>=false, sin tráiler renderizado no
    /// se publica nada (video obligatorio).
    /// </summary>
    private async Task<string?> PublishReelAsync(
        AnimeNewsItem item, NewsContent content, IReadOnlyList<string> images,
        VideoAcquisition? video, bool allowSlideshow, CancellationToken ct)
    {
        try
        {
            // Cadena de formatos, de mejor a más simple:
            //   1. Tráiler CON SU AUDIO ORIGINAL + titular + slides informativas
            //      (el embebido del artículo, o el ENCONTRADO por búsqueda)
            //   2. Slideshow de escenas (cover + puntos clave + CTA, con música)
            //   3. Motion-card de capas (tarjeta única, con música)
            RenderedReel? render = null;
            byte[] coverJpeg;
            // Atribución CC del track. INVARIANTE: solo se asigna en la rama del
            // SLIDESHOW, que es la única donde una pista nuestra realmente suena.
            // El reel de tráiler usa el audio del video, así que acá queda null y
            // su caption sale sin ninguna línea de música: acreditar un track que
            // nadie escucha no tiene sentido.
            string? musicCredit = null;
            string? sourceVideo = null;

            if (video is { Candidate: { } candidate, ClipPath: { } clipPath })
            {
                try
                {
                    // Slides informativas para DESPUÉS del tráiler: desde
                    // sep-2026, SOLO el CTA de cierre (maxKeyPoints: 0 →
                    // cover + CTA, y el cover se descarta porque el tráiler
                    // es la apertura). Los puntos clave que iban acá vivían
                    // en los últimos 10,5 s de un reel con 12 % de retención
                    // mediana: no los veía nadie, y estirar el video hundía
                    // la finalización. El contenido no se pierde — el titular
                    // va quemado sobre el video y el cuerpo entero, en el
                    // caption. Sin crédito de música: suena el audio del tráiler.
                    var allSlides = await imageService.GenerateReelSlidesAsync(
                        item, content, images, maxKeyPoints: 0, ct: ct);
                    var infoSlides = allSlides.Skip(1).ToList();

                    var (hook, overlay) = imageService.GenerateVideoReelLayers(content);
                    render = await videoService.GenerateTrailerReelAsync(
                        clipPath, hook, overlay, infoSlides, candidate.DurationSeconds,
                        candidate.SubtitlesPath, ct);
                    sourceVideo = VideoKey(candidate.Url);
                    logger.LogInformation("AnimeNews: reel con TRÁILER para \"{Title}\" ({Url}{Subs})",
                        Truncate(item.Title, 60), candidate.Url,
                        candidate.SubtitlesPath is null ? "" : ", subs es quemados");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not FfmpegNotAvailableException)
                {
                    logger.LogWarning(ex, "Trailer reel render failed");
                }
                finally
                {
                    TrailerDownloadService.CleanUp(clipPath);
                    if (candidate.SubtitlesPath is not null)
                        TrailerDownloadService.CleanUp(candidate.SubtitlesPath);
                }
            }

            if (render is null && !allowSlideshow)
            {
                logger.LogWarning(
                    "AnimeNews: sin reel con video para \"{Title}\" y la corrida exige video — no se publica",
                    Truncate(item.Title, 60));
                return null;
            }

            if (render is null)
            {
                // La música CC/propia es SOLO para el slideshow — el reel de
                // tráiler usa el audio original del video.
                var music = await musicService.SelectAndDownloadForNewsAsync(
                    content.Headline, content.Lede, item.RssGuid, ct);
                musicCredit = music?.Track.Attribution;

                try
                {
                    var slides = await imageService.GenerateReelSlidesAsync(
                        item, content, images, maxKeyPoints: 3, ct: ct);
                    coverJpeg  = slides[0];
                    render     = await videoService.GenerateSlideshowAsync(
                        slides, music?.Mp3, music?.Track.StartSeconds ?? 0, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not FfmpegNotAvailableException)
                {
                    logger.LogWarning(ex, "Slideshow render failed — falling back to single motion card");
                    var (background, overlay) = await imageService.GenerateStoryLayersAsync(
                        item, content, images, ct: ct);
                    coverJpeg  = await imageService.GenerateStoryAsync(item, content, images, ct);
                    render     = await videoService.GenerateMotionCardAsync(
                        background, overlay, music?.Mp3, music?.Track.StartSeconds ?? 0, ct);
                }
            }
            else
            {
                // El cover del reel de tráiler es la tarjeta editorial con la foto
                coverJpeg = await imageService.GenerateStoryAsync(item, content, images, ct);
            }

            var baseName = $"news-{item.SourceKey}-{item.Id.ToString("N")[..8]}";
            var videoUrl = await api.UploadVideoAsync(render.Mp4, $"{baseName}-reel.mp4", ct);

            // Cover best-effort: si el upload falla, el reel sale igual (sin miniatura linda)
            string? coverUrl = null;
            try { coverUrl = await api.UploadImageAsync(coverJpeg, $"{baseName}-reel-cover.jpg", ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Reel cover upload failed — publishing without cover_url");
            }

            var caption = BuildCaption(content, musicCredit);
            // Crear + esperar + publicar CON reintento: el 6-sep-2026 dos reels
            // ya renderizados murieron en "Container ... terminal status: ERROR"
            // mientras el video seguía sirviéndose bien desde Cloudinary. El
            // container quemado no se recupera, se crea uno nuevo con la misma URL.
            var mediaId = await api.CreateWaitPublishAsync(
                token => api.CreateReelContainerAsync(videoUrl, caption, shareToFeed: true, coverUrl, token),
                VideoProcessingTimeout, ct);

            // La duración se guarda DESPUÉS de que el reel realmente se publicó.
            // Setearla antes del upload dejaba filas con la duración de un reel
            // que nunca salió: si el upload o el container fallan (caso real del
            // 6-sep-2026, "Container ... terminal status: ERROR"), la excepción
            // devuelve null y sale el carrusel de respaldo, pero el SaveChanges
            // del finally persistía igual el dato. Cualquier análisis que filtre
            // por `ig_reel_duration_seconds IS NOT NULL` levantaba ese ruido.
            //
            // No se recupera después: la API de insights no expone la duración, y
            // sin ella solo se puede mirar watch time absoluto, que está acotado
            // por la duración. Es el dato que faltaba para calcular retención.
            item.IgReelDurationSeconds = render.DurationSeconds;
            item.IgReelSourceVideo = sourceVideo;
            if (sourceVideo is not null) usedVideos.Add(sourceVideo);

            logger.LogInformation("AnimeNews: published REEL for [{Source}] {Title} → {MediaId}",
                item.SourceKey, Truncate(item.Title, 60), mediaId);
            return mediaId;
        }
        catch (FfmpegNotAvailableException ex)
        {
            logger.LogWarning("AnimeNews: reel skipped — {Reason}", ex.Message);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AnimeNews: failed to publish reel for {Title}", Truncate(item.Title, 60));
            return null;
        }
    }

    // ── Búsqueda del video de la noticia por IA ─────────────────────────────

    /// <summary>
    /// Cuando el artículo no embebe un video usable, lo BUSCA en YouTube:
    /// Gemini decide si la noticia amerita video y de QUÉ TIPO — tráiler, tema
    /// musical (opening/ending/MV) o corto/video especial — y arma la query;
    /// sin IA cae a la heurística por keywords. Para temas y cortos el
    /// requisito de español no aplica (el video ES la noticia: una canción
    /// japonesa o una animación). Best-effort → plan sin candidatos.
    /// </summary>
    private async Task<NewsVideoPlan> FindNewsVideoAsync(AnimeNewsItem item, CancellationToken ct)
    {
        var recent = igSettings.TrailerSearchRecentOnly;
        string? query = null;
        string? subject = null;
        var kind = NewsVideoKind.Trailer;

        if (!string.IsNullOrWhiteSpace(aiSettings.ApiKey))
        {
            string? response = null;
            try
            {
                response = await gemini.GenerateAsync(
                    "Sos productor de video de un noticiero de anime. Decidí si para esta noticia corresponde " +
                    "buscar en YouTube un video OFICIAL para usarlo de fondo en el reel, y de qué tipo: " +
                    "\"trailer\" si la noticia anuncia un tráiler/teaser/PV, nueva temporada, película, " +
                    "adaptación a anime o fecha de estreno; " +
                    "\"tema\" si presenta un opening, ending, tema musical o video musical (MV); " +
                    "\"corto\" si presenta un corto animado, video especial o de aniversario. " +
                    "NO corresponde para novelas o manga sin anime confirmado, figuras, eventos, rankings, " +
                    "fallecimientos ni polémicas. \"obra\": el nombre de la obra COPIADO LITERAL del titular, " +
                    "completo y con su subtítulo. NO lo traduzcas, NO lo pases a romaji y NO lo cambies por " +
                    "otra entrega de la misma franquicia aunque la conozcas más: si el titular dice " +
                    "\"Code Geass: Star Chaser Aspal\", la obra es exactamente esa (para \"tema\" SIEMPRE el " +
                    "ARTISTA: el upload oficial de un MV/opening lleva al artista y la canción, no a la " +
                    "serie) — se usa para verificar que el video encontrado sea de ESA obra y no de otra. " +
                    "La query: para \"trailer\", la obra + \"tráiler oficial español latino\" (la audiencia " +
                    "es LATAM y canales como Crunchyroll en Español suben esa versión — ej.: \"Solo Leveling " +
                    "temporada 2 tráiler oficial español latino\"); para \"tema\", SOLO artista + canción + " +
                    "tipo (ej.: \"MYTH & ROID Why? RED induction MV\", \"Ikimonogakari Sayonara Lara Music " +
                    "Video\") — NUNCA el título licenciado de la serie en la query: los videos fan " +
                    "(lyrics/reaction/covers) lo repiten en sus títulos y entierran al upload oficial, que " +
                    "titula en japonés/romaji; si no conocés artista y canción, la obra en romaji + " +
                    "\"opening\" u \"ending\" a secas; para \"corto\", la obra + qué video es, como lo " +
                    "titularía el upload oficial (ej.: \"Mob Psycho 100 anniversary special movie\"). " +
                    "Respondé SOLO un JSON: {\"buscar\": true|false, \"tipo\": \"trailer\"|\"tema\"|\"corto\", " +
                    "\"obra\": \"...\", \"query\": \"...\"}",
                    $"Titular: {item.Title}\nResumen: {Truncate(item.Summary ?? string.Empty, 400)}",
                    useWebSearch: false, ct);

                // ExtractJsonObject: Gemma (fallback de cuota) envuelve el JSON en
                // prosa, y hasta flash-lite con JSON mode metió texto extra tras el
                // objeto — parsear crudo tiró 4 corridas a la heurística (16-17 jul).
                using var doc = System.Text.Json.JsonDocument.Parse(GeminiClient.ExtractJsonObject(response));
                if (!doc.RootElement.TryGetProperty("buscar", out var buscar) || !buscar.GetBoolean())
                {
                    // La IA dice que no amerita video. Se la respeta SALVO que el
                    // titular anuncie material audiovisual explícito: "Orbitals
                    // estrena video musical junto con detalles de vinilo con
                    // opening y ending" recibió buscar:false y el reel salió sin
                    // video (18-ago-2026). Peor todavía, ese camino dejaba
                    // WantsVideo=false y salteaba TODA la escalera de respaldos.
                    var announced = HeuristicVideoQuery(item.Title);
                    if (announced is null)
                    {
                        logger.LogInformation("AnimeNews: la noticia no amerita video según IA — slideshow");
                        return NewsVideoPlan.None;
                    }

                    logger.LogInformation(
                        "AnimeNews: la IA dijo que no amerita video pero el titular anuncia {Kind} — se busca igual → \"{Query}\"",
                        announced.Value.Kind, announced.Value.Query);
                    (query, kind) = announced.Value;
                }
                else
                {
                    if (doc.RootElement.TryGetProperty("query", out var q))
                        query = q.GetString();
                    if (doc.RootElement.TryGetProperty("obra", out var o))
                        subject = o.GetString();
                    if (doc.RootElement.TryGetProperty("tipo", out var tipo))
                        kind = ParseVideoKind(tipo.GetString());

                    // El prompt lo pide, pero el nombre se verifica igual: buscar
                    // otra obra termina sin video o, peor, con el tráiler equivocado.
                    if (HeadlineVideoSearch(item.Title, subject, kind) is { } own)
                    {
                        logger.LogInformation(
                            "AnimeNews: la IA cambió la obra del titular (\"{Subject}\") — se busca \"{Work}\"",
                            subject, own.Work);
                        (subject, query) = own;
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Warning (no Debug): si la IA falla acá — cuota agotada, típico —
                // la decisión cae a la heurística y queremos verlo en los logs.
                // El response crudo va al log: los JsonReaderException de prod
                // fueron indescifrables sin él.
                logger.LogWarning(ex,
                    "AnimeNews: decisión de video por IA falló — heurística. Respuesta: {Response}",
                    response is null ? "(sin respuesta)" : Truncate(response, 300));
            }
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            var heuristic = HeuristicVideoQuery(item.Title);
            if (heuristic is null)
            {
                logger.LogInformation("AnimeNews: el titular no anuncia material audiovisual — slideshow");
                return NewsVideoPlan.None;
            }
            (query, kind) = heuristic.Value;
        }

        // La noticia AMERITA video: pase lo que pase con YouTube, el plan viaja
        // al caller para que el respaldo de X vía IA corra igual — la garantía
        // "si el video existe, el reel sale con video" depende de esto (hueco
        // real 18-jul: la búsqueda no dio candidato y los respaldos ni corrieron).
        var plan = new NewsVideoPlan([], true, query!, subject, kind);

        // ── Temas (opening/ending/MV) y cortos: el video ES la noticia ──────
        // El idioma no aplica (canción japonesa / animación) pero el upload
        // tiene que ser oficial.
        if (kind is NewsVideoKind.ThemeSong or NewsVideoKind.Short)
        {
            var candidates = new List<TrailerCandidate>();

            // Subject COMBINADO artista+obra: los MV oficiales titulan por el
            // artista (Tanya/MYTH & ROID, 17-jul) y los creditless por el ANIME
            // (Cat and Dragon, 18-jul) - con el subject solo artista, el
            // creditless oficial no matcheaba ni un token y la relevancia lo
            // tiraba. MentionsSubject acepta >=2 tokens.
            var themeSubject = $"{subject} {TrailerDownloadService.SubjectFromTitle(item.Title)}".Trim();
            logger.LogInformation("AnimeNews: buscando {Kind} en YouTube -> \"{Query}\" (obra: {Subject})",
                kind, query, themeSubject);
            candidates.AddRange(await trailerService.SearchManyAsync(
                query, requireSpanish: false, kind, themeSubject, recentOnly: recent, ct: ct));

            // Escalera: si la query de la IA no encontro nada, probar la
            // heuristica (obra + palabra de tipo). Una query recargada de
            // serie+artista+cancion atrae videos fan que repiten todas esas
            // palabras y entierran al oficial (caso real 17-jul: Tanya the
            // Evil / MYTH & ROID - los 6 resultados eran mashups y covers).
            var heur = HeuristicVideoQuery(item.Title);
            if (candidates.Count == 0 && heur is not null && heur.Value.Query != query)
            {
                logger.LogInformation("AnimeNews: reintento con query heuristica -> \"{Query}\"", heur.Value.Query);
                candidates.AddRange(await trailerService.SearchManyAsync(
                    heur.Value.Query, requireSpanish: false, kind, themeSubject, recentOnly: recent, ct: ct));
            }

            // Los cortos tienen dialogo: si hay subs es manuales, se queman. Solo
            // se buscan para el PRIMER candidato - bajarlos para todos serian N
            // llamadas de yt-dlp por un extra best-effort. Si el primero no se
            // puede bajar, el suplente va sin subs: es la noticia igual.
            if (candidates.Count > 0 && kind == NewsVideoKind.Short)
            {
                var shortSubs = await trailerService.DownloadSpanishSubtitlesAsync(candidates[0].Url, ct);
                if (shortSubs is not null) candidates[0] = candidates[0] with { SubtitlesPath = shortSubs };
            }
            return plan with { Candidates = Dedupe(candidates) };
        }

        // Trailer: cadena espanol -> cualquier idioma + subs es quemados
        logger.LogInformation("AnimeNews: buscando trailer en YouTube -> \"{Query}\" (obra: {Subject})",
            query, subject ?? "(derivada de la query)");

        // Los en espanol van primero en la lista: son los preferidos. Los de
        // otro idioma quedan detras como suplentes.
        var spanish = new List<TrailerCandidate>(
            await trailerService.SearchManyAsync(
                query, requireSpanish: true, subject: subject, recentOnly: recent, ct: ct));

        // 2do intento: sin versión latina, el tráiler oficial en cualquier
        // idioma — con subtítulos es manuales quemados si existen, y si no, en
        // su idioma original (último recurso, toggle abajo).
        var anyQuery = StripSpanishSuffix(query);
        var any = new List<TrailerCandidate>(
            await trailerService.SearchManyAsync(
                anyQuery, requireSpanish: false, subject: subject, recentOnly: recent, ct: ct));

        // Escalera: misma red de seguridad que en temas — si la query de la IA
        // no dio candidato en ninguno de los dos pasos, se prueba la heurística.
        if (spanish.Count == 0 && any.Count == 0)
        {
            var heur = HeuristicVideoQuery(item.Title);
            if (heur is not null && heur.Value.Kind == NewsVideoKind.Trailer && heur.Value.Query != query)
            {
                logger.LogInformation("AnimeNews: reintento con query heurística → \"{Query}\"", heur.Value.Query);
                spanish.AddRange(await trailerService.SearchManyAsync(
                    heur.Value.Query, requireSpanish: true, subject: subject, recentOnly: recent, ct: ct));
                any.AddRange(await trailerService.SearchManyAsync(
                    StripSpanishSuffix(heur.Value.Query),
                    requireSpanish: false, subject: subject, recentOnly: recent, ct: ct));
            }
        }

        // Los que no estan en espanol llevan subtitulos es quemados si existen.
        // Solo se buscan para el primero de esa tanda: es el que mas chances
        // tiene de usarse y cada busqueda es una llamada de yt-dlp.
        if (any.Count > 0)
        {
            var subs = await trailerService.DownloadSpanishSubtitlesAsync(any[0].Url, ct);
            if (subs is not null)
            {
                logger.LogInformation("AnimeNews: trailer {Url} con subtitulos es para quemar", any[0].Url);
                any[0] = any[0] with { SubtitlesPath = subs };
            }
            else if (igSettings.TrailerOriginalLanguageFallback)
            {
                // Ultimo recurso (decision del usuario, jul-2026): el trailer
                // oficial va en su idioma original - el titular y las slides en
                // espanol encima dan el contexto, y el video correcto en japones
                // vale mas que un slideshow (la relevancia ya esta garantizada
                // por el gate de obra).
                logger.LogInformation(
                    "AnimeNews: trailer {Url} sin version latina ni subs es - va en idioma original", any[0].Url);
            }
            else
            {
                logger.LogInformation(
                    "AnimeNews: trailers sin version latina ni subtitulos manuales en espanol - descartados");
                any.Clear();
            }
        }

        return plan with { Candidates = Dedupe([.. spanish, .. any]) };
    }

    /// <summary>Candidatos sin URLs repetidas, respetando el orden de preferencia.</summary>
    private static IReadOnlyList<TrailerCandidate> Dedupe(IEnumerable<TrailerCandidate> candidates)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return [.. candidates.Where(c => seen.Add(c.Url))];
    }

    /// <summary>
    /// Resultado de la decisión de video: si la noticia AMERITA video
    /// (<see cref="WantsVideo"/>), la query/obra/tipo viajan al caller para que
    /// el respaldo de X vía IA corra aunque YouTube no haya dado candidato.
    /// </summary>
    private sealed record NewsVideoPlan(
        IReadOnlyList<TrailerCandidate> Candidates, bool WantsVideo, string Query, string? Subject, NewsVideoKind Kind)
    {
        public static readonly NewsVideoPlan None = new([], false, "", null, NewsVideoKind.Trailer);
    }

    private static NewsVideoKind ParseVideoKind(string? tipo) => tipo?.ToLowerInvariant() switch
    {
        "tema"  => NewsVideoKind.ThemeSong,
        "corto" => NewsVideoKind.Short,
        _       => NewsVideoKind.Trailer,
    };

    // Solo URLs de post de X/Twitter reales — la IA a veces devuelve links a
    // perfiles, búsquedas o YouTube; nada de eso sirve acá.
    private static readonly System.Text.RegularExpressions.Regex TweetUrlRegex =
        new(@"^https?://(www\.)?(x|twitter)\.com/[A-Za-z0-9_]+/status/\d+/?$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Busca en X (Twitter) el post de una cuenta OFICIAL con el video de la
    /// noticia — el respaldo cuando YouTube encontró el video pero la descarga
    /// está bloqueada desde CI (18-jul-2026: X no bloquea a los runners).
    /// Gemini CON GROUNDING encuentra la URL real (Gemma no tiene grounding:
    /// sin cuota de Gemini este respaldo no corre — best-effort); la URL se
    /// valida contra su metadata real en ValidateOfficialPostAsync antes de
    /// usarse. Devuelve el candidato o null (→ slideshow).
    /// </summary>
    private async Task<TrailerCandidate?> FindTweetVideoAsync(AnimeNewsItem item, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(aiSettings.ApiKey)) return null;

        GeminiResult? response = null;
        try
        {
            response = await gemini.GenerateDetailedAsync(
                "Buscá en X (Twitter) el post de una cuenta OFICIAL que contenga el VIDEO promocional " +
                "de esta noticia de anime (tráiler/teaser/opening/MV/corto). Cuentas válidas, en orden " +
                "de preferencia: @crunchyroll_la o @crunchyroll_es (versión en español), la cuenta " +
                "oficial de la obra o del juego/franquicia (los anuncios grandes SIEMPRE se publican " +
                "ahí — ej.: @Wuthering_Waves, @shingeki), la del artista (para MVs), su estudio o " +
                "distribuidor (Aniplex, TOHO animation, KADOKAWA…). Buscá con varios términos: nombre " +
                "de la obra + \"trailer\", + \"PV\", + \"anime\", en inglés y japonés. Tiene que ser un " +
                "post REAL y reciente con el video SUBIDO al post (no un link a YouTube); si la " +
                "búsqueda muestra la URL x.com/... o twitter.com/... del post, devolvé esa URL exacta. " +
                "Respondé SOLO un JSON: {\"url\": \"https://x.com/<cuenta>/status/<id>\"} " +
                "o {\"url\": null} si no encontrás ninguno.",
                $"Titular: {item.Title}\nResumen: {Truncate(item.Summary ?? string.Empty, 300)}",
                // groundingEssential: sin google_search esta llamada no busca
                // nada, inventa una URL de X. Con esto un 429 de grounding no
                // baja a Gemma (8 de 8 corridas de sep-2026 terminaban en "la IA
                // no encontró post de X usable", que ocultaba la causa real).
                useWebSearch: true, groundingEssential: true, ct: ct);

            using var doc = System.Text.Json.JsonDocument.Parse(GeminiClient.ExtractJsonObject(response.Text));
            var url = doc.RootElement.TryGetProperty("url", out var u)
                      && u.ValueKind == System.Text.Json.JsonValueKind.String
                ? u.GetString()
                : null;
            if (url is null || !TweetUrlRegex.IsMatch(url.Trim()))
            {
                logger.LogInformation("AnimeNews: la IA no encontró post de X usable ({Url})", url ?? "null");
                return null;
            }

            logger.LogInformation("AnimeNews: post de X candidato → {Url}", url.Trim());
            return await trailerService.ValidateOfficialPostAsync(
                url.Trim(), TrailerDownloadService.SubjectFromTitle(item.Title), ct: ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "AnimeNews: búsqueda del post de X falló. Respuesta: {Response}",
                response is null ? "(sin respuesta)" : Truncate(response.Text, 200));
            return null;
        }
    }

    /// <summary>
    /// Saca el sufijo de idioma ("español latino") de la query para la pasada
    /// en CUALQUIER idioma. Compara token a token SIN diacríticos y no contra
    /// un literal: el literal <c>"espanol latino"</c> (sin ñ) que dejó el
    /// PR #167 nunca matcheaba la query real —que la escriben el prompt de la
    /// IA y <see cref="HeuristicVideoQuery"/> CON ñ—, así que la pasada
    /// relajada corría la MISMA query en español y la escalera de idioma no
    /// existía. Entre el 24-ago y el 5-sep-2026 eso dejó sin video a las obras
    /// sin doblaje latino ("KochiKame: Tokyo Beat Cops tráiler oficial español
    /// latino" → 0 resultados, dos veces) y duplicó los requests a YouTube
    /// desde la misma IP de WARP. Público estático para tests.
    /// </summary>
    public static string StripSpanishSuffix(string query) =>
        string.Join(' ', query
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(w => !SpanishSuffixWords.Contains(TrailerDownloadService.Normalize(w))));

    // Formas ya normalizadas (minúsculas sin diacríticos) — se comparan contra
    // el token normalizado, nunca contra el crudo.
    private static readonly HashSet<string> SpanishSuffixWords =
        new(StringComparer.Ordinal) { "espanol", "latino" };

    /// <summary>
    /// Fallback sin IA: solo busca cuando el titular anuncia material
    /// audiovisual, y clasifica el tipo (el orden importa: "estrena un corto"
    /// o "estrena opening" NO son noticias de tráiler aunque digan "estren").
    /// La query se arma con la OBRA del titular (SubjectFromTitle: palabras
    /// significativas SIN lo citado entre comillas — «lleno de magia» en la
    /// query dio literalmente 0 resultados en YouTube, caso real 16-jul) + el
    /// sufijo del tipo: el titular completo como query devolvía 0 resultados
    /// en prod (frases largas en español no matchean nada en YouTube). Para
    /// tráilers apunta a la versión doblada/subtitulada LATAM; para temas y
    /// cortos el idioma no aplica. Público estático para tests.
    /// </summary>
    public static (string Query, NewsVideoKind Kind)? HeuristicVideoQuery(string title)
    {
        // Sin diacríticos para detectar el tipo ("vídeo musical" = "video musical")
        var t = TrailerDownloadService.Normalize(title);
        var obra = TrailerDownloadService.SubjectFromTitle(title);
        if (obra.Length == 0) return null;

        if (ThemeWords.Any(t.Contains))
        {
            var themeWord = t.Contains("opening") ? "opening"
                          : t.Contains("ending") ? "ending"
                          : "mv";
            return ($"{obra} {themeWord}", NewsVideoKind.ThemeSong);
        }

        if (ShortFilmWords.Any(t.Contains)) return ($"{obra} special movie", NewsVideoKind.Short);

        return AudiovisualWords.Any(t.Contains)
            ? ($"{obra} tráiler oficial español latino", NewsVideoKind.Trailer)
            : null;
    }

    /// <summary>
    /// Si la "obra" que devolvió la IA tiene palabras que NO están en el titular,
    /// devuelve la obra del titular y su query; null si la IA la respetó. Caso
    /// real 16-dic-2026: "Code Geass: Star Chaser Aspal anuncia…" se buscó como
    /// "Code Geass: Rozé of the Recapture" y la corrida terminó sin publicar.
    /// No aplica a temas: ahí la obra es el ARTISTA, que puede no estar en el
    /// titular. Público estático para tests.
    /// </summary>
    public static (string Work, string Query)? HeadlineVideoSearch(
        string title, string? aiWork, NewsVideoKind kind)
    {
        if (kind == NewsVideoKind.ThemeSong || string.IsNullOrWhiteSpace(aiWork)) return null;

        var inTitle = NormalizedWords(title);
        var fromAi = NormalizedWords(aiWork);
        if (fromAi.IsSubsetOf(inTitle)) return null;

        if (WorkNameFromTitle(title) is not { } work) return null;

        // "Sega estrena el corto de Sonic…": lo que va antes del verbo es la
        // empresa y la obra de la IA sale del resto del titular → vale la suya.
        if (fromAi.Overlaps(inTitle) && !fromAi.Overlaps(NormalizedWords(work))) return null;

        return (work, kind == NewsVideoKind.Short
            ? $"{work} special movie"
            : $"{work} tráiler oficial español latino");
    }

    private static HashSet<string> NormalizedWords(string text) =>
        TrailerDownloadService.SignificantWords(text)
            .Select(TrailerDownloadService.Normalize).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// El nombre de la obra tal como está escrito en el titular: lo que va antes
    /// del verbo de la noticia, sin "El anime de…" ni "[Latinoamérica]". Null si
    /// el titular no tiene esa forma ("Anuncian la adaptación de…").
    /// SubjectFromTitle arrastra palabras de la noticia ("Code Geass Star Chaser
    /// Aspal cuatro partes incorporaciones") y YouTube devuelve 0 resultados.
    /// Público estático para tests.
    /// </summary>
    public static string? WorkNameFromTitle(string title)
    {
        var text = RegionTagRegex().Replace(title, string.Empty);
        var verb = HeadlineVerbRegex().Match(text);
        if (!verb.Success) return null;

        var name = text[..verb.Index];
        // "Las villanas toman el control: El anime Dual Shadow Precure revela…"
        var intro = WorkIntroRegex().Matches(name).LastOrDefault();
        if (intro is not null) name = name[(intro.Index + intro.Length)..];
        name = QuoteCharsRegex().Replace(name, string.Empty).Trim(' ', ',', ':', '-', '–', '—');

        var words = TrailerDownloadService.SignificantWords(name).Count;
        return words is > 0 and <= MaxWorkNameWords ? name : null;
    }

    // Más largo que esto no es un nombre sino media noticia.
    private const int MaxWorkNameWords = 12;

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*(?:\[[^\]]*\]\s*)+")]
    private static partial System.Text.RegularExpressions.Regex RegionTagRegex();

    [System.Text.RegularExpressions.GeneratedRegex("[\"“”«»]")]
    private static partial System.Text.RegularExpressions.Regex QuoteCharsRegex();

    // Primer verbo de noticia, con los auxiliares que lo preceden ("ya", "se").
    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?<=\S)\s+(?:(?:ya|se|no|también)\s+)*(?:anunci(?:a|an|ó)|estren(?:a|an|ó|ará|arán)|revel(?:a|an|ó)|" +
        @"confirm(?:a|an|ó)|present(?:a|an|ó)|muestran?|lanz(?:a|an|ó|ará)|compart(?:e|en|ió)|public(?:a|an|ó)|" +
        @"celebran?|regresan?|vuelven?|llegan?|llegar(?:á|án)|tiene|tienen|tendr(?:á|án)|contar(?:á|án)|" +
        @"recib(?:e|en|irá)|adelantan?|detallan?|suman?|fijan?|inician?|será|serán|está|están)(?=\s)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex HeadlineVerbRegex();

    // Lo que presenta a la obra sin ser parte de su nombre.
    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?:^\s*|:\s+)(?:(?:el|la|los|las)\s+)?(?:(?:nuev[oa]|primer[oa]?|segunda|tercera|cuarta)\s+)?" +
        @"(?:anime|película|obra de teatro|temporada(?:\s+\d+)?|parte|serie|adaptación|live[- ]action)(?:\s+(?:live[- ]action|animada|al anime))*" +
        @"\s+(?:de\s+)?",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex WorkIntroRegex();

    // Listas de detección de HeuristicVideoQuery. Se comparan contra `t`, que
    // sale de Normalize() (minúsculas SIN diacríticos), así que se normalizan
    // ACÁ en vez de confiar en cómo se escriba cada entrada: los literales
    // acentuados que había ("tráiler", "película", "adaptación") no matcheaban
    // nunca y solo sobrevivían por sus duplicados sin tilde.
    private static readonly string[] ThemeWords =
        Normalized("opening", "ending", "video musical", "tema musical", "videoclip", "video clip", "music video");

    private static readonly string[] ShortFilmWords =
        Normalized("corto animado", "cortometraje", "video especial", "aniversario");

    // "estren" (raíz) cubre estreno/estrena/estrenará — "estrena un corto
    // animado" se caía por buscar el sustantivo exacto (bug real, jul-2026).
    // "live action" SIN guion va aparte del guionado: "The Apothecary Diaries
    // dará el salto al live action en 2028" salió sin video el 3-sep-2026
    // porque solo estaba la forma con guion.
    private static readonly string[] AudiovisualWords =
        Normalized("tráiler", "teaser", "avance", "temporada", "película",
                   "live-action", "live action", "adaptación", "estren");

    private static string[] Normalized(params string[] words) =>
        [.. words.Select(TrailerDownloadService.Normalize).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// ¿El titular anuncia material audiovisual (tráiler/opening/corto)? Las
    /// corridas de carrusel común lo usan para POSTERGAR esas noticias: sin
    /// esto, una noticia de opening caía en el slot de carrusel (sin video) en
    /// vez de esperar al próximo slot de reel. Público estático para tests.
    /// </summary>
    public static bool HasAudiovisualSignal(string title) => HeuristicVideoQuery(title) is not null;

    // ── Caption ──────────────────────────────────────────────────────────────

    // Instagram caption limit is 2200 characters.
    private const int IgCaptionMaxChars = 2200;

    // Always-on base hashtags. No "ñ" (Instagram mangles "#animeespañol") and no spaces.
    private static readonly string[] BaseHashtags =
        ["anime", "animelatino", "animenoticias", "manga", "otaku", "sheicobanime"];

    /// <summary>
    /// Gancho de compartir que abre el caption. Instagram corta el caption a
    /// ~125 caracteres: ese primer renglón es lo ÚNICO que se lee sin tocar
    /// "más". Hasta sep-2026 ahí iba "📰 {headline}" — exactamente el texto que
    /// ya está quemado en el video/cover, o sea que el espacio más valioso del
    /// post se gastaba en repetir lo que el usuario acababa de leer.
    ///
    /// Ahora abre pidiendo el share, que es el mecanismo de distribución medido:
    /// los 48 reels con ≥10 shares (16 % del output) concentran el 62 % de todas
    /// las views, y los que tienen al menos un repost hacen 6,9× la mediana del
    /// resto. El titular no se pierde: sigue en el cover y en las slides.
    /// </summary>
    private static readonly string[] ShareHooks =
    [
        "Mandale esto a quien lo estaba esperando 👇",
        "Etiquetá a quien tiene que ver esto 👇",
        "Compartilo con quien sigue esta serie 👇",
        "¿A quién le mandarías esta noticia? 👇",
        "Guardalo y mandáselo a tu grupo otaku 👇",
    ];

    /// <summary>
    /// Elige el gancho de forma estable a partir del titular — variedad a lo
    /// largo del feed sin depender de <c>string.GetHashCode</c>, que .NET
    /// aleatoriza por proceso (dos corridas darían ganchos distintos para la
    /// misma noticia y el test no sería reproducible). Público para tests.
    /// </summary>
    public static string PickShareHook(string seed)
    {
        var sum = 0;
        foreach (var c in seed) sum = (sum + c) % 4096;
        return ShareHooks[sum % ShareHooks.Length];
    }

    /// <summary>
    /// Builds the Instagram caption from the already-rewritten content: el gancho
    /// de compartir, the original editorial body (the rewrite — never the source
    /// text; ahora más largo/profundo que las slides), a CTA, smart hashtags and
    /// the handle. El cuerpo se presupuesta para que los hashtags y el @ nunca
    /// queden fuera del límite de IG (2200).
    ///
    /// <paramref name="musicCredit"/>: la atribución CC del track, cuando el
    /// slideshow usó uno que la exige. Va como ÚLTIMA línea, después del @. Se
    /// dibujaba sobre el video hasta sep-2026 y se sacó de ahí — ocupaba un
    /// renglón del reel con algo que al espectador no le dice nada. Pero no se
    /// puede simplemente omitir: CC BY obliga a acreditar, y el caption es un
    /// lugar aceptado para hacerlo.
    ///
    /// Llega con valor SOLO en los reels de slideshow, donde esa pista es el
    /// audio de la pieza. Los reels de tráiler suenan con el audio del video y
    /// pasan null, así que su caption no lleva ninguna línea de música.
    /// </summary>
    private string BuildCaption(NewsContent content, string? musicCredit = null)
    {
        var header = $"{PickShareHook(content.Headline)}\n\n";

        // El "pie" fijo (CTA + hashtags + handle) se arma primero para saber cuánto
        // espacio real queda para el cuerpo — así un caption largo nunca corta los
        // hashtags.
        var tail = new StringBuilder();
        tail.Append("🔔 Seguinos para más noticias de anime\n");
        tail.Append("▶️ Mirá anime gratis · Link en la bio\n\n");
        tail.Append(BuildHashtags(content.Hashtags));
        if (!string.IsNullOrWhiteSpace(igSettings.Handle))
            tail.Append("\n\n@").Append(igSettings.Handle);
        if (!string.IsNullOrWhiteSpace(musicCredit))
            tail.Append("\n\n").Append(musicCredit);

        var bodyBudget = IgCaptionMaxChars - header.Length - tail.Length;

        var body = content.Caption?.Trim() ?? string.Empty;
        if (bodyBudget > 0 && body.Length > bodyBudget)
            body = body[..bodyBudget].TrimEnd();

        var sb = new StringBuilder();
        sb.Append(header);
        if (body.Length > 0) sb.Append(body).Append("\n\n");
        sb.Append(tail);

        var result = sb.ToString();
        return result.Length <= IgCaptionMaxChars ? result : result[..IgCaptionMaxChars].TrimEnd();
    }

    /// <summary>Merges the base hashtags with the AI's topic hashtags (deduped, sanitized).</summary>
    private static string BuildHashtags(IReadOnlyList<string> aiTags)
    {
        var tags = BaseHashtags.Concat(aiTags)
            .Select(t => t.TrimStart('#').Replace(" ", "").Replace("#", "").ToLowerInvariant())
            .Where(t => t.Length is > 1 and < 30)
            .Distinct()
            .Take(14)
            .Select(t => "#" + t);
        return string.Join(" ", tags);
    }

    // ── Image gathering ─────────────────────────────────────────────────────────

    /// <summary>
    /// Collects every usable media for the item: the stored cover plus any in-body
    /// images from the article page (best-effort re-fetch), AND the videos
    /// embedded in the article (YouTube + post de X) — el reel los usa antes que
    /// cualquier búsqueda.
    /// </summary>
    private async Task<(IReadOnlyList<string> Images, IReadOnlyList<string> VideoUrls, string? TweetUrl)> GatherMediaAsync(
        AnimeNewsItem item, CancellationToken ct)
    {
        var images = new List<string>();
        IReadOnlyList<string> videoUrls = [];
        string? tweetUrl = null;
        if (!string.IsNullOrWhiteSpace(item.ImageUrl)) images.Add(item.ImageUrl!);
        if (string.IsNullOrWhiteSpace(item.ArticleUrl))
            return (images, videoUrls, null);

        // El "artículo" de un canal oficial es el video mismo: no hay página que leer.
        if (OfficialChannels.IsOfficialSource(item.SourceKey))
        {
            if (images.Count > 0) images.Insert(0, OfficialUpload.LargeThumbnail(images[0]));
            return (images, [item.ArticleUrl], null);
        }

        try
        {
            var http = httpFactory.CreateClient("news-rss");
            // Crunchyroll es una SPA: el cuerpo de la nota (y sus embeds) sale
            // de su API de noticias, no del HTML.
            var storyApi = AnimeNewsFeedService.CrunchyrollStoryApiUrl(item.ArticleUrl);
            using var resp = await http.GetAsync(storyApi ?? item.ArticleUrl, ct);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (storyApi is null)
                {
                    images.AddRange(AnimeNewsFeedService.ExtractArticleImages(body));
                    // De un HTML solo el PRIMERO: los widgets de "notas
                    // relacionadas" traen miniaturas de YouTube de otras noticias.
                    videoUrls = AnimeNewsFeedService.ExtractArticleVideoUrls(body, max: 1);
                }
                else
                {
                    // El JSON es solo la nota: openings y endings vienen de a dos.
                    videoUrls = AnimeNewsFeedService.ExtractArticleVideoUrls(body);
                }
                tweetUrl = AnimeNewsFeedService.ExtractArticleTweetUrl(body);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "AnimeNews: could not gather extra media for {Title}", Truncate(item.Title, 50));
        }

        return (images.Distinct().Take(6).ToList(), videoUrls, tweetUrl);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string SlideFileName(AnimeNewsItem item, int index) =>
        $"news-{item.SourceKey}-{item.Id.ToString("N")[..8]}-{index}.jpg";

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}
