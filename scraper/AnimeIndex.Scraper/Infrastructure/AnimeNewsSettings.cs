namespace AnimeIndex.Scraper.Infrastructure;

public class AnimeNewsSettings
{
    /// <summary>
    /// Maximum news items to post per run. Con el cron curado (4 corridas/día) cada corrida
    /// publica solo la más relevante del pool → mantener en 1 (subirlo vuelve a spamear).
    /// </summary>
    public int MaxPerRun { get; set; } = 1;

    /// <summary>Only consider news items published in the last N hours.</summary>
    public int MaxAgeHours { get; set; } = 48;

    /// <summary>
    /// Con video obligatorio (Instagram__NewsRequireVideo): cuántas noticias del
    /// pool se prueban por corrida hasta encontrar una con video. Cada intento
    /// sin video cuesta ~30-60 s de búsqueda y validación, y el job tiene que
    /// terminar dentro del timeout del workflow.
    /// </summary>
    public int MaxVideoAttempts { get; set; } = 4;

    /// <summary>
    /// Pasados estos minutos buscando video no se arranca otra noticia. El job
    /// tiene timeout de 20 min y pasarse CANCELA a mitad de la publicación: hay
    /// que dejar lugar al setup (~3), al render (hasta ~5) y a la espera de Meta
    /// (hasta 6). Un día de bot-check puede comerse varios minutos por intento.
    /// </summary>
    public int VideoSearchBudgetMinutes { get; set; } = 6;

    /// <summary>
    /// Formato forzado de la corrida — lo setea el workflow. Desde sep-2026 las 7
    /// corridas programadas son "reel"; "post" quedó solo para disparos manuales.
    ///   "reel" → siempre Reel (sin dedup de 24 h — el cron ya espacia los horarios).
    ///   "post" → nunca Reel (carrusel/imagen común, como siempre).
    ///   vacío u otro valor → automático: máx. un reel por 24 h (corridas manuales
    ///   o entornos sin el env var; era el comportamiento original).
    /// </summary>
    public string RunFormat { get; set; } = string.Empty;

    /// <summary>
    /// "express" = corrida intermedia que publica SOLO un anuncio recién salido de
    /// un canal oficial. Si no hay ninguno con fandom, no publica nada.
    /// </summary>
    public bool IsExpressRun => string.Equals(RunFormat, "express", StringComparison.OrdinalIgnoreCase);

    public bool IsReelRun => IsExpressRun || string.Equals(RunFormat, "reel", StringComparison.OrdinalIgnoreCase);

    /// <summary>Tope de reels por día de Argentina, sumando fijas y express. 0 = sin tope (corridas a mano).</summary>
    public int MaxReelsPerDay { get; set; } = 4;

    /// <summary>
    /// Cuántos reels de canal oficial puede haber en el día para que una express
    /// todavía publique. Reserva lugar para los horarios que mejor midieron (12-16 h).
    /// </summary>
    public int MaxExpressPerDay { get; set; } = 2;

    /// <summary>Una express no publica si hubo otro reel hace menos de esto.</summary>
    public int ExpressMinGapMinutes { get; set; } = 90;

    /// <summary>Antigüedad máxima del video para una express. Cubre la madrugada, sin corridas de 0 a 8 h.</summary>
    public int ExpressMaxAgeHours { get; set; } = 12;

    /// <summary>
    /// Canales oficiales japoneses que se leen además de los medios en español.
    /// Afuera a propósito: Avex (casi todo conciertos) y Kyoto Animation (sin
    /// pestaña de videos).
    /// </summary>
    public List<OfficialChannelConfig> OfficialChannels { get; set; } =
    [
        new() { Key = "aniplex",  ChannelId = "UC14QT5j2nQI8lKBCGtrrBQA" },
        new() { Key = "toho",     ChannelId = "UC14Yc2Qv92DMuyNRlHvpo2Q" },
        new() { Key = "mappa",    ChannelId = "UCjfAEJZdfbIjVHdo5yODfyQ" },
        new() { Key = "tms",      ChannelId = "UCkVvAm5jb62IMIJQj4wPVGA" },
        new() { Key = "jump",     ChannelId = "UC47AYUs8AVU1QsT5LhpXjaw" },
        new() { Key = "kadokawa", ChannelId = "UCY5fcqgSrQItPAX_Z5Frmwg" },
        new() { Key = "bandai",   ChannelId = "UCQ5URCSs1f5Cz9rh-cDGxNQ" },
        new() { Key = "pony",     ChannelId = "UCb-ekPowbBlQhyt7ZXPiu5Q" },
        new() { Key = "toei",     ChannelId = "UCLhgIX2L5ZCaWdlaxR_oTAg" },
    ];

    public bool IsPostRun => string.Equals(RunFormat, "post", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Maximum key-point (headline) slides between the cover and the closing CTA in a news
    /// carousel. Total slides = 1 (cover) + up to MaxContentSlides + 1 (CTA). With the AI
    /// producing 3–5 key points, 5 gives rich carousels of up to 7 slides. Instagram allows 10.
    /// </summary>
    public int MaxContentSlides { get; set; } = 5;

    /// <summary>
    /// RSS feeds to poll. All feeds must publish in Spanish — no English sources.
    /// Add new feeds via env vars (AnimeNews__Feeds__N__Key etc.) without redeploying.
    /// Feeds without images in their RSS still work: AnimeNewsFeedService resolves
    /// og:image + body from the article page. Items with no resolvable image are skipped.
    /// </summary>
    public List<NewsFeedConfig> Feeds { get; set; } =
    [
        // SomosKudasai — principal sitio de noticias anime en español (LATAM).
        // URL canónica del feed = /noticias/feed/ (200 directo). OJO: /feed/ da 404
        // y /rss hace 301 a http:// (downgrade HTTPS→HTTP que .NET NO sigue por
        // seguridad → fallaba desde CI). RSS 2.0 con media:content 1280×720.
        new() { Key = "kudasai", Url = "https://somoskudasai.com/noticias/feed/" },

        // Anmosugoi — sitio mexicano de anime/manga (LATAM), español.
        // RSS sin imágenes → la portada se resuelve vía og:image de la página del artículo.
        new() { Key = "anmosugoi", Url = "https://anmosugoi.com/feed/" },

        // MangaLatam — noticias de anime/manga (LATAM), español. Blogspot RSS 2.0;
        // la portada se resuelve vía og:image del artículo.
        new() { Key = "mangalatam", Url = "https://www.mangalatam.com/feeds/posts/default?alt=rss" },

        // Crunchyroll Noticias — oficial, español LATAM (es-419). RSS del API
        // service (la URL "bonita" /es/news/rss devuelve la SPA, no XML). Trae
        // media:thumbnail y content:encoded completo; la página del artículo es
        // una SPA de 14KB sin contenido (og:image = favicon 96px, que el gate de
        // calidad de fotos descarta solo). Los tráilers NO vienen embebidos en el
        // RSS, pero sí en la API de la nota (AnimeNewsFeedService.CrunchyrollStoryApiUrl).
        new() { Key = "crunchyroll", Url = "https://cr-news-api-service.prd.crunchyrollsvc.com/v1/es-419/rss" },
    ];

    public bool IsEnabled => Feeds.Count > 0;
}

public class OfficialChannelConfig
{
    /// <summary>Identificador corto; en la DB queda como "yt-&lt;key&gt;".</summary>
    public string Key { get; set; } = null!;
    /// <summary>Id del canal de YouTube (UC…).</summary>
    public string ChannelId { get; set; } = null!;
}

public class NewsFeedConfig
{
    /// <summary>Short unique identifier stored in the DB (e.g. "kudasai").</summary>
    public string Key { get; set; } = null!;
    /// <summary>Full RSS feed URL.</summary>
    public string Url { get; set; } = null!;
}
