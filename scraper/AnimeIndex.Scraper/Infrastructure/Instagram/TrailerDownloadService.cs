using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AnimeIndex.Scraper.Infrastructure.Instagram;

/// <summary>
/// Tráiler elegido: URL watch + duración (para armar el reel).
/// <paramref name="SubtitlesPath"/>: archivo .vtt con subtítulos MANUALES en
/// español para quemar en el video — solo cuando el tráiler no está en español
/// pero tiene subs oficiales (el caller lo limpia con CleanUp al terminar).
/// </summary>
public sealed record TrailerCandidate(string Url, double DurationSeconds, string? SubtitlesPath = null);

/// <summary>
/// Qué tipo de video presenta la noticia. Define las palabras clave que dan
/// confianza en la búsqueda y si aplica el requisito de español:
///   • Trailer  — tráiler/teaser/PV: tiene diálogo/texto, se exige versión en
///                español (o subs manuales para quemar).
///   • ThemeSong — opening/ending/video musical: ES una canción (japonesa por
///                naturaleza), el idioma no aplica; solo uploads oficiales.
///   • Short    — corto animado/video especial/aniversario: el video ES la
///                noticia; se acepta el original (con subs es si existen).
/// </summary>
public enum NewsVideoKind { Trailer, ThemeSong, Short }

/// <summary>
/// Descarga un tráiler/PV de YouTube con yt-dlp para usarlo en el Reel de
/// noticias (formato "video + titular" — los PV son material promocional que
/// los estudios publican para difusión; va CON SU AUDIO ORIGINAL, que es lo
/// que la gente quiere escuchar). También BUSCA el tráiler en YouTube
/// (ytsearch) cuando el artículo no embebe ninguno — que es el caso típico.
///
/// Best-effort por diseño: yt-dlp puede faltar (dev local), YouTube puede
/// bloquear IPs de datacenter, el video puede estar region-locked — TODO
/// devuelve null y el reel cae al slideshow de imágenes. Nunca rompe nada.
///
/// El caller es dueño del archivo devuelto (borrar el directorio al terminar).
/// </summary>
public partial class TrailerDownloadService(
    InstagramSettings settings,
    ILogger<TrailerDownloadService> logger)
{
    // 4 min: el CDN de bilibili (última red) tira ~115 KiB/s hacia los runners
    // (ronda 9: 12MB en 107s) — con 2 min un opening de 720p moría en la línea
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(75);

    // Cuántos resultados de búsqueda evaluar por query
    private const int SearchResults = 6;

    // Separador improbable en títulos para el --print de yt-dlp (un "|" solo
    // aparece en títulos de anime todo el tiempo)
    private const string FieldSeparator = "|~|";

    /// <summary>
    /// Descarga el video CON su audio original (≤720p — el sonido del tráiler
    /// es parte del atractivo del reel) y devuelve la ruta del MP4, o null si
    /// algo falló. El bloqueo anti-bot de YouTube vía WARP es probabilístico
    /// POR REQUEST (en la misma corrida la búsqueda pasa y la descarga falla;
    /// ~1 de 3 descargas murió así el 15-17 jul-2026) — ante bot-check o 403
    /// se reintenta UNA vez.
    /// </summary>
    public async Task<string?> DownloadAsync(string videoUrl, CancellationToken ct = default)
    {
        var (path, retryable) = await DownloadOnceAsync(videoUrl, null, ct);
        if (path is not null || !retryable) return path;

        // El reintento va con OTRO set de clientes: el bot-check se aplica por
        // (cliente, video, IP), asi que repetir el MISMO comando rinde poco --
        // el 24-ago-2026 los dos intentos identicos del trailer de Tokyo
        // Revengers comieron el mismo "Sign in to confirm you're not a bot".
        var retryClients = settings.YtDlpRetryPlayerClients;
        logger.LogInformation(
            "Reintentando descarga tras bloqueo transitorio de YouTube (clientes: {Clients}): {Url}",
            string.IsNullOrWhiteSpace(retryClients) ? "los mismos" : retryClients, videoUrl);
        await Task.Delay(TimeSpan.FromSeconds(8), ct);
        return (await DownloadOnceAsync(videoUrl, retryClients, ct)).Path;
    }

    /// <summary>Un intento de descarga; Retryable = el fallo fue bot-check/403 (transitorio).</summary>
    private async Task<(string? Path, bool Retryable)> DownloadOnceAsync(
        string videoUrl, string? playerClientsOverride, CancellationToken ct)
    {
        var workDir = Path.Join(Path.GetTempPath(), $"ig-trailer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        var outputPath = Path.Join(workDir, "trailer.mp4");

        var psi = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(settings.YtDlpPath) ? "yt-dlp" : settings.YtDlpPath,
            // Video H.264 ≤720p + su pista de audio (yt-dlp los muxea con el
            // ffmpeg del sistema); fallbacks progresivos por si el formato
            // exacto no existe. Clientes por DEFECTO + runtime JS + salida por
            // WARP (CommonArgs): forzar android_vr murió el 2-ago-2026, cuando
            // YouTube empezó a exigirle GVS PO token y a devolver 403 en la
            // descarga (yt-dlp#17348). Configurable vía Instagram__YtDlpPlayerClients.
            Arguments =
                "-f \"bv*[height<=720][ext=mp4]+ba[ext=m4a]/bv*[height<=720]+ba/b[height<=720]/best\" " +
                "--merge-output-format mp4 " +
                CommonArgs(videoUrl, playerClientsOverride) +
                "--no-playlist --max-filesize 150M --socket-timeout 20 " +
                $"-o \"{outputPath}\" \"{videoUrl}\"",
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        try
        {
            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Process.Start returned null");

            var stderr = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DownloadTimeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* ya salió */ }
                catch (System.ComponentModel.Win32Exception) { /* best-effort */ }
                logger.LogWarning("yt-dlp timeout ({Min} min) para {Url} — reel cae a slideshow",
                    DownloadTimeout.TotalMinutes, videoUrl);
                CleanUp(workDir);
                return (null, false);
            }

            if (process.ExitCode != 0 || !File.Exists(outputPath))
            {
                var tail = stderr.ToString();
                if (tail.Length > 500) tail = tail[^500..];
                logger.LogWarning("yt-dlp falló (exit {Code}) para {Url}: {Err} — reel cae a slideshow",
                    process.ExitCode, videoUrl, tail);
                CleanUp(workDir);
                // Bot-check y 403 del CDN son por-request: valen un reintento
                return (null, tail.Contains("Sign in to confirm") || tail.Contains("HTTP Error 403"));
            }

            var mb = new FileInfo(outputPath).Length / 1024.0 / 1024.0;
            logger.LogInformation("Tráiler descargado: {Url} → {Mb:F1} MB", videoUrl, mb);
            return (outputPath, false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // yt-dlp no instalado (dev local) — el workflow de CI sí lo instala
            logger.LogInformation("yt-dlp no encontrado ('{Path}') — reel cae a slideshow", psi.FileName);
            CleanUp(workDir);
            return (null, false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Descarga de tráiler falló para {Url} — reel cae a slideshow", videoUrl);
            CleanUp(workDir);
            return (null, false);
        }
    }

    // ── Búsqueda del tráiler en YouTube ──────────────────────────────────────

    /// <summary>
    /// El MEJOR candidato de la búsqueda, o null. Envoltorio de
    /// <see cref="SearchManyAsync"/> para los llamadores que solo quieren uno.
    /// </summary>
    public async Task<TrailerCandidate?> SearchAsync(
        string query, bool requireSpanish = true,
        NewsVideoKind kind = NewsVideoKind.Trailer, string? subject = null,
        string searchPrefix = "ytsearch", bool recentOnly = false,
        CancellationToken ct = default)
        => (await SearchManyAsync(query, requireSpanish, kind, subject, searchPrefix, recentOnly, ct))
            .FirstOrDefault();

    /// <summary>
    /// URL de resultados de YouTube con el filtro "subido este mes" (el
    /// parámetro <c>sp</c> que arma la propia UI de YouTube). yt-dlp la recorre
    /// igual que un <c>ytsearch</c>, con los mismos campos en modo plano.
    /// Público estático para tests.
    /// </summary>
    public static string YouTubeRecentSearchUrl(string query) =>
        $"https://www.youtube.com/results?search_query={Uri.EscapeDataString(query)}&sp=EgIIBA%253D%253D";

    /// <summary>
    /// Busca el video en YouTube (ytsearch de yt-dlp, sin descargar nada) y
    /// devuelve TODOS los candidatos confiables, del mejor al peor (lista vacía
    /// si ninguno da confianza). Devuelve varios a propósito: el caller baja por
    /// la lista hasta que uno se descargue, porque el mejor candidato puede
    /// morir por causas ajenas a su calidad — bot-check de YouTube, video
    /// borrado, region-lock o age-gate. Quedarse con uno solo tiró el reel de
    /// Tokyo Revengers del 24-ago-2026: había 6 tráilers válidos y solo se
    /// probó el primero.
    /// <paramref name="requireSpanish"/>=false relaja el requisito
    /// de idioma (tráiler oficial en cualquier idioma al que después se le
    /// queman subtítulos es, o un opening/corto donde el idioma no aplica —
    /// en ese modo el upload tiene que ser OFICIAL). <paramref name="kind"/>
    /// define qué palabras clave dan confianza. <paramref name="subject"/> es
    /// el nombre de la obra: el resultado TIENE que referenciarla (ver
    /// PickBestSearchResult) — sin esto, YouTube rellena las búsquedas sin
    /// buen match con tráilers populares de cine que pasan todos los otros
    /// filtros. Mismo best-effort que la descarga.
    /// </summary>
    /// <param name="recentOnly">Solo videos subidos en el último mes (filtro
    /// "este mes" de YouTube). Sin esto, la búsqueda de "Spice and Wolf
    /// temporada 2 tráiler" publicó el tráiler de 2022 de la temporada 1, y la
    /// de Aoashi T2 el de 2022 — la obra correcta pero no el video de la
    /// noticia (oct-2026). Solo aplica a YouTube.</param>
    public async Task<IReadOnlyList<TrailerCandidate>> SearchManyAsync(
        string query, bool requireSpanish = true,
        NewsVideoKind kind = NewsVideoKind.Trailer, string? subject = null,
        string searchPrefix = "ytsearch", bool recentOnly = false,
        CancellationToken ct = default)
    {
        // Las comillas romperían el parseo de argumentos del proceso
        var sanitized = query.Replace('"', ' ').Trim();
        if (sanitized.Length == 0) return [];

        var target = recentOnly && IsYouTube(searchPrefix)
            ? $"\"{YouTubeRecentSearchUrl(sanitized)}\" --playlist-end {SearchResults} "
            : $"\"{searchPrefix}{SearchResults}:{sanitized}\" ";

        var psi = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(settings.YtDlpPath) ? "yt-dlp" : settings.YtDlpPath,
            // --flat-playlist: solo metadata de los resultados (rápido, una
            // sola llamada); la selección del mejor candidato es nuestra. En
            // YouTube el plano ya trae título/duración/canal y si el canal está
            // VERIFICADO; fuera de YouTube NO (ver ResolveFlatResultsAsync).
            // searchPrefix "bilisearch" = búsqueda en bilibili.
            // OJO: su API de búsqueda es inestable — responde HTTP 412 seguido,
            // siempre desde las IPs de WARP y a veces también directo (ago-2026).
            Arguments =
                target +
                $"--flat-playlist --print \"%(id)s{FieldSeparator}%(duration)s{FieldSeparator}%(title)s{FieldSeparator}%(channel)s{FieldSeparator}%(url)s{FieldSeparator}%(channel_is_verified)s\" " +
                CommonArgs(searchPrefix) +
                "--no-warnings --socket-timeout 20",
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        try
        {
            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Process.Start returned null");

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(SearchTimeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* ya salió */ }
                catch (System.ComponentModel.Win32Exception) { /* best-effort */ }
                logger.LogWarning("yt-dlp search timeout para \"{Query}\" — reel cae a slideshow", query);
                return [];
            }

            var lines = stdout.ToString()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (process.ExitCode != 0 && lines.Length == 0)
            {
                var tail = stderr.ToString();
                if (tail.Length > 400) tail = tail[^400..];
                logger.LogWarning("yt-dlp search falló (exit {Code}) para \"{Query}\": {Err}",
                    process.ExitCode, query, tail);
                return [];
            }

            // Fuera de YouTube, --flat-playlist devuelve SOLO id y url: duración,
            // título y canal llegan "NA" y PickBestSearchResult no puede validar
            // NADA — la última red de bilibili dio 0 candidatos en 13 de 13
            // corridas (17-21 ago-2026) por esto. Cada resultado se resuelve
            // aparte para tener su metadata real (el extractor individual sí
            // responde; el 412 es de la API de búsqueda).
            if (!IsYouTube(searchPrefix))
                lines = await ResolveFlatResultsAsync(lines, ct);

            var ranked = PickRankedSearchResults(lines, requireSpanish, kind, subject ?? query);
            if (ranked.Count == 0)
            {
                // Los resultados evaluados van al log: sin ellos los post-mortems
                // de "por qué este reel salió sin video" son a ciegas (jul-2026)
                logger.LogInformation(
                    "Búsqueda de {Kind} sin candidato confiable{Lang} para \"{Query}\" ({Count} resultados): {Results}",
                    kind, requireSpanish ? " en español" : "", query, lines.Length,
                    string.Join(" ∥ ", lines.Select(l => l.Length > 110 ? l[..110] : l)));
                return [];
            }

            // La URL viene del propio resultado (%(url)s). Sintetizar la de
            // YouTube a partir del id era un bug latente de la red de bilibili:
            // un id de bilibili producía un watch?v= inexistente.
            var candidates = ranked
                .Select(r => new TrailerCandidate(
                    r.Url ?? $"https://www.youtube.com/watch?v={r.Id}", r.DurationSeconds))
                .ToList();

            logger.LogInformation(
                "Búsqueda de {Kind} para \"{Query}\": {Count} candidato(s) confiable(s) → {Urls}",
                kind, query, candidates.Count,
                string.Join(", ", candidates.Take(4).Select(c => c.Url)));
            return candidates;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            logger.LogInformation("yt-dlp no encontrado ('{Path}') — sin búsqueda de tráiler", psi.FileName);
            return [];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Búsqueda de tráiler falló para \"{Query}\"", query);
            return [];
        }
    }

    /// <summary>
    /// Elige el mejor resultado de búsqueda (líneas "id|~|duración|~|título|~|canal"
    /// del --print de yt-dlp). REQUISITO DE IDIOMA (pedido del usuario): el tráiler
    /// tiene que estar en español (doblaje latino o subtítulos incrustados) — la
    /// audiencia es LATAM. Los canales tipo "Crunchyroll en Español" suben la
    /// versión doblada/subtitulada de casi todos los tráilers grandes. Además exige
    /// la palabra clave del tipo de video en el título o canal oficial. Sin
    /// candidato confiable devuelve null y el reel cae al slideshow: mejor sin
    /// video que con el video equivocado.
    ///
    /// <paramref name="requireSpanish"/>=false relaja SOLO el idioma (tráiler con
    /// subs a quemar, o un opening/corto donde el idioma no aplica) pero a cambio
    /// EXIGE señal de upload oficial: sin el filtro de español, un video fan en
    /// inglés titulado "trailer" quedaría primero (pasó en prod: reel publicado
    /// con un video de comentario en inglés — YouTube ADEMÁS auto-traduce títulos
    /// según la región del requester, así que el título que vemos vía WARP puede
    /// venir "en español" aunque el video no lo esté).
    ///
    /// <paramref name="subject"/>: el nombre de la obra (o la query completa —
    /// las palabras de relleno son stopwords). REGLA DE RELEVANCIA: la mayoría
    /// estricta de sus tokens significativos tiene que aparecer en el título o
    /// canal del resultado. Sin esto, cuando la obra no tiene tráiler en
    /// español YouTube rellena con tráilers de CINE en español que pasan TODOS
    /// los demás filtros (pasó en prod 14-15 jul: "Project X" para Tsugumi
    /// Project, "Faraway Downs" para From Far Away, "La Piel Que Habito" y
    /// "Contratiempo" — todos de canales Warner oficiales, con "tráiler" en el
    /// título y duración de tráiler). Público estático para tests.
    /// </summary>
    public static (string Id, double DurationSeconds, string? Url)? PickBestSearchResult(
        IReadOnlyList<string> printedLines, bool requireSpanish = true,
        NewsVideoKind kind = NewsVideoKind.Trailer, string? subject = null)
        => PickRankedSearchResults(printedLines, requireSpanish, kind, subject) is [var first, ..]
            ? first
            : null;

    /// <summary>
    /// TODOS los resultados que pasan los filtros, del más al menos confiable.
    /// Existe porque quedarse con uno solo tiraba reels sin video de gusto: el
    /// 24-ago-2026 la búsqueda de "Tokyo Revengers War of the Three Titans Arc"
    /// devolvió 6 tráilers válidos, el elegido comió el bot-check de YouTube en
    /// sus dos intentos y el reel salió como slideshow SIN haber probado los
    /// otros 5. También cubre el video borrado, el region-locked y el que pide
    /// login: con lista, el caller sigue bajando por la lista hasta que uno entra.
    /// Mismos filtros y mismo puntaje que <see cref="PickBestSearchResult"/>, que
    /// ahora es "el primero de esta lista". Público estático para tests.
    /// </summary>
    public static IReadOnlyList<(string Id, double DurationSeconds, string? Url)> PickRankedSearchResults(
        IReadOnlyList<string> printedLines, bool requireSpanish = true,
        NewsVideoKind kind = NewsVideoKind.Trailer, string? subject = null)
    {
        var subjectTokens = subject is null
            ? []
            : SignificantWords(subject).Select(Normalize).ToList();

        // El orden de relevancia de YouTube desempata a igual puntaje, así que
        // el orden de llegada se preserva (OrderByDescending es estable).
        var scored = new List<(int Score, (string Id, double DurationSeconds, string? Url) Result)>();

        foreach (var parts in printedLines.Select(line => line.Split(FieldSeparator)))
        {
            if (parts.Length < 4) continue;

            var id = parts[0].Trim();
            if (id.Length < 6) continue;
            double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var duration);
            var title = parts[2].ToLowerInvariant();
            var channel = parts[3].ToLowerInvariant();
            // 5to campo opcional (%(url)s): la URL canónica del resultado. Sin
            // él, el caller sintetiza la de YouTube desde el id.
            var url = parts.Length > 4 && parts[4].Trim() is { Length: > 0 } u && u != "NA"
                ? u
                : null;
            // 6to campo opcional (%(channel_is_verified)s): "True" o "NA". Solo
            // las búsquedas de YouTube lo traen; sin el campo rigen las reglas
            // de siempre.
            bool? channelVerified = parts.Length > 5 ? parts[5].Trim() == "True" : null;

            // Relevancia: el video tiene que ser DE LA OBRA, no solo "un tráiler
            // oficial en español" — mejor slideshow que la película equivocada
            var subjectVerified = subjectTokens.Count > 0
                && MentionsSubject(subjectTokens, $"{title} {channel}");
            if (subjectTokens.Count > 0 && !subjectVerified)
                continue;

            var officialChannel = OfficialChannelRegex().IsMatch(channel) || channelVerified == true;
            // Con el dato de verificación disponible, la confianza la da el
            // CANAL y no el título: "Official Trailer" en el título lo escriben
            // igual las cuentas que resuben (x_anime_boy_x, MiracuStream, Geek
            // Realm Hub, "AnimeVibe Official"…). De 17 reels con video del
            // 1 al 5-oct-2026, 7 eran resubidas de canales no verificados, y una
            // ya está borrada por copyright.
            if (channelVerified is not null && !officialChannel) continue;
            // Subtítulos o doblaje a OTRO idioma: un VOSTFR o un "Legendado"
            // no le sirve a una audiencia LATAM (Crunchyroll FR, verificado,
            // ganaba la búsqueda de Aoashi T2).
            if (ForeignLanguageRegex().IsMatch($"{title} {channel}")) continue;

            var official = officialChannel
                || title.Contains("official") || title.Contains("oficial")
                || channel.Contains("official") || title.Contains("公式") || channel.Contains("公式");
            var kindMatch = KindWordRegex(kind).IsMatch(title);

            // Requisito de idioma: sin señal de español en título o canal, afuera
            if (requireSpanish && !SpanishRegex().IsMatch(title) && !SpanishRegex().IsMatch(channel)) continue;
            // Sin el filtro de idioma: upload oficial, O palabra del tipo + obra
            // VERIFICADA — los uploads oficiales japoneses no siempre llevan
            // marcador (caso real 18-jul: "Cat and Dragon Creditless Opening
            // Movie" del canal 宝島 rechazado, era EL video de la noticia), y un
            // reupload limpio muestra el mismo video. Sin subject verificado el
            // requisito de oficial se mantiene (regresión Novagesis: video fan
            // con "tráiler" en el título auto-traducido).
            if (!requireSpanish && !official && !(kindMatch && subjectVerified)) continue;
            // Contenido de fans (reacciones/reviews/resúmenes/trailers falsos): nunca
            if (FanContentRegex().IsMatch(title)) continue;
            // Más de 6 min no es material promocional: episodio, compilado, live
            if (duration > 360) continue;

            var score = 0;
            if (kindMatch) score += 4;
            // El upload del distribuidor oficial gana aunque el título no diga
            // "trailer"; a igual puntaje, el orden de relevancia de YouTube
            // desempata (el primero se queda).
            if (officialChannel) score += 6;
            else if (official) score += 2;
            if (duration is >= 10 and <= 300) score += 2;  // teasers arrancan en ~15s

            // Sin keyword del tipo de video NI canal oficial (score < 4) no hay confianza
            if (score >= 4) scored.Add((score, (id, duration, url)));
        }

        return [.. scored.OrderByDescending(x => x.Score).Select(x => x.Result)];
    }

    /// <summary>Palabras clave que confirman que el resultado es el tipo de video buscado.</summary>
    private static Regex KindWordRegex(NewsVideoKind kind) => kind switch
    {
        NewsVideoKind.ThemeSong => ThemeWordRegex(),
        NewsVideoKind.Short     => ShortWordRegex(),
        _                       => TrailerWordRegex(),
    };

    // ── Relevancia (el resultado tiene que mencionar la obra) ───────────────

    /// <summary>
    /// Palabras significativas de un titular/obra EN SU FORMA ORIGINAL (sirven
    /// para armar queries legibles): saca stopwords (artículos, verbos de
    /// noticia, palabras de formato tráiler/opening/…), años y tokens cortos.
    /// Público estático: el publisher lo usa para armar la query heurística.
    /// </summary>
    public static List<string> SignificantWords(string text)
    {
        var candidates = WordSplitRegex().Split(text)
            .Where(word => word.Length >= 3)
            .Select(word => (Word: word, Norm: Normalize(word)))
            .Where(x => x.Norm.Length >= 3
                        && !SubjectStopWords.Contains(x.Norm)
                        && !YearRegex().IsMatch(x.Norm));

        // Dedupe con estado (primera aparición gana) — esto sí queda en el loop
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var (word, norm) in candidates)
            if (seen.Add(norm))
                result.Add(word);
        return result;
    }

    /// <summary>
    /// La OBRA de un titular, para armar queries de búsqueda: descarta lo
    /// citado entre comillas — los descriptores citados NO son la obra y
    /// rompen la búsqueda (caso real 16-jul-2026: «lleno de magia» dentro de
    /// la query de BanG Dream! YUME∞MITA devolvió 0 resultados en YouTube;
    /// sin esas palabras el 1er resultado era el tráiler oficial en español) —
    /// y filtra el resto con SignificantWords. Si el recorte deja vacío
    /// (titular entero entre comillas), se usa el titular completo.
    /// Público estático para tests.
    /// </summary>
    public static string SubjectFromTitle(string title)
    {
        var unquoted = QuotedSegmentRegex().Replace(title, " ");
        var words = SignificantWords(unquoted);
        if (words.Count == 0) words = SignificantWords(title);
        return string.Join(' ', words);
    }

    // «…», “…” y "…" — citas de titular. Las comillas simples se dejan en paz
    // por los apóstrofos de títulos en inglés (The Ogre's Bride, JoJo's).
    [GeneratedRegex("«[^»]*»|“[^”]*”|\"[^\"]*\"")]
    private static partial Regex QuotedSegmentRegex();

    /// <summary>
    /// ¿El texto (título+canal del resultado, ya normalizado por Normalize)
    /// menciona la obra? Mayoría de tokens como palabra completa, O al menos
    /// DOS tokens: el subject de un tema viaja combinado (artista + obra —
    /// "suis Yorushika Cat Dragon") porque los MV titulan por el artista y los
    /// creditless por el anime (casos reales 17-18 jul); exigir mayoría del
    /// combinado rechazaba ambos. "Project X" matchea 1 de 2 tokens de
    /// "Tsugumi Project" → afuera (el caso real), y un token único ("Frieren")
    /// alcanza con aparecer.
    /// </summary>
    private static bool MentionsSubject(IReadOnlyList<string> subjectTokens, string haystack)
    {
        var normalized = Normalize(haystack);
        var matched = subjectTokens.Count(t =>
            Regex.IsMatch(normalized, $@"\b{Regex.Escape(t)}\b"));
        return matched >= 2 || matched * 2 > subjectTokens.Count;
    }

    /// <summary>
    /// Minúsculas sin diacríticos, para comparar tokens (tráiler = trailer).
    /// Público estático: el publisher lo usa para detectar el tipo de video
    /// en titulares con acentos ("vídeo musical").
    /// </summary>
    public static string Normalize(string text)
    {
        var decomposed = text.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var kept = decomposed
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .ToArray();
        return new string(kept).Normalize(NormalizationForm.FormC);
    }

    // Stopwords (formas normalizadas): artículos/preposiciones, verbos típicos
    // de titular, palabras de medio y de formato de video — lo que queda son
    // los tokens que identifican a la OBRA.
    private static readonly HashSet<string> SubjectStopWords = new(StringComparer.Ordinal)
    {
        // artículos / preposiciones / conectores (es + en)
        "los", "las", "una", "uno", "unos", "unas", "del", "con", "para", "por",
        "como", "este", "esta", "esto", "sus", "que", "mas", "sin", "the", "and",
        "with", "for", "its", "his", "her", "from", "sobre", "entre", "desde",
        "hasta", "tras",
        // verbos y muletillas de titular
        "anuncia", "anuncian", "estrena", "estrenan", "estrenara", "estreno",
        "estrenos", "revela", "revelan", "confirma", "confirman", "confirmado",
        "llega", "llegara", "llegaran", "tendra", "tendran", "lanza", "lanzan",
        "presenta", "presentan", "comparte", "compartio", "regresa", "regresan",
        "inicia", "tiene", "sera", "seran", "muestra", "celebra",
        // palabras de medio / formato de noticia
        "anime", "manga", "novela", "novelas", "serie", "series", "pelicula",
        "peliculas", "temporada", "temporadas", "parte", "live", "action",
        "adaptacion", "fecha", "nuevo", "nueva", "nuevos", "nuevas", "primer",
        "primera", "segundo", "segunda", "gran", "grupo", "staff", "elenco",
        "arte", "promocional",
        // Palabras de "material gráfico" que ensucian la query sin identificar
        // la obra: "revela un nuevo tráiler e imagen promocional" mandaba
        // "…Arc imagen PV" a bilibili y volvía con longplays de videojuegos
        // (24-ago-2026).
        "imagen", "imagenes", "visual", "visuales", "poster", "posters",
        "clave", "ilustracion", "portada", "reparto",
        "enero", "febrero", "marzo", "abril", "mayo", "junio", "julio", "agosto",
        "septiembre", "octubre", "noviembre", "diciembre",
        // palabras de formato de video (van en el sufijo de la query, no son obra)
        "trailer", "teaser", "avance", "oficial", "official", "espanol",
        "latino", "opening", "ending", "video", "musical", "corto", "animado",
        "cortometraje", "especial", "aniversario", "creditless", "creditos",
        "promo", "special", "movie", "song", "music", "theme",
    };

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+")]
    private static partial Regex WordSplitRegex();

    [GeneratedRegex(@"^(19|20)\d{2}$")]
    private static partial Regex YearRegex();

    // Frontera de palabra SEGURA PARA TÍTULOS JAPONESES. `\b` se apoya en `\w`,
    // que en .NET incluye kanji y kana (categoría Unicode Lo), así que entre la
    // "V" de "PV" y el "第" de "PV第2弾" NO hay frontera y `\bpv\b` no matchea —
    // y así es exactamente como titulan los canales oficiales japoneses
    // ("第1弾PV", "本予告PV"). Estos lookarounds sacan a los ideogramas del
    // concepto de "carácter de palabra", con lo cual un kanji corta la palabra
    // igual que lo haría un espacio.
    //
    // Importa más allá del video embebido: en la BÚSQUEDA, kindMatch vale 4
    // puntos de score y habilita el escape `kindMatch && subjectVerified`, así
    // que sin esto todos los PV japoneses puntuaban de menos. Verificado el
    // 6-sep-2026 contra el título real del run 34055519423: pasa a matchear sin
    // aflojar ningún negativo ("trailers", "pvc", "spv", "pv2" siguen sin dar).
    private const string WordStart = @"(?<![\w-[\p{Lo}]])";
    private const string WordEnd   = @"(?![\w-[\p{Lo}]])";

    // trailer/teaser/PV/avance en varios idiomas; la frontera evita falsos
    // positivos (p. ej. "pvp"). 予告/特報/ティザー son los usos japoneses
    // estándar; 预告 es el chino de bilibili.
    [GeneratedRegex(WordStart + @"(trailer|tráiler|teaser|avance|pv|promo)" + WordEnd + @"|予告|特報|ティザー|预告", RegexOptions.IgnoreCase)]
    private static partial Regex TrailerWordRegex();

    // opening/ending/MV: incluye los usos japoneses (主題歌 = theme song,
    // ノンクレジット/ノンテロップ = creditless, オープニング/エンディング,
    // OP/ED映像) y "creditless" de los uploads oficiales.
    [GeneratedRegex(WordStart + @"(opening|ending|mv|music video|video musical|theme)" + WordEnd + @"|主題歌|ノンクレジット|ノンテロップ|オープニング|エンディング|op映像|ed映像|creditless", RegexOptions.IgnoreCase)]
    private static partial Regex ThemeWordRegex();

    // corto animado / video especial / aniversario: 特別映像 = special movie,
    // 短編 = short, 記念 = conmemorativo (aniversarios).
    [GeneratedRegex(WordStart + @"(short|corto|cortometraje|special|especial|anniversary|aniversario)" + WordEnd + @"|特別|短編|記念", RegexOptions.IgnoreCase)]
    private static partial Regex ShortWordRegex();

    // Señal de que el video está en español: doblaje latino o subtítulos
    // incrustados ("Crunchyroll en Español", "TRÁILER OFICIAL (Doblaje latino)",
    // "en español", "subtitulado"…). "Anime Onegai" es distribuidor LATAM.
    // "spanish": YouTube traduce los nombres de canal según la región del
    // requester (visto en vivo vía WARP: "Crunchyroll in Spanish").
    // OJO: nada de palabras tipo "tráiler" acá — YouTube auto-traduce TÍTULOS
    // según región, así que un video fan en inglés puede llegar con el título
    // en español; "tráiler" traducido no dice nada del idioma del video (bug
    // real: reel publicado con un video de comentario en inglés, jul-2026).
    [GeneratedRegex(@"españ|espanol|spanish|castellano|latino|latam|doblaje|doblad|subtitulad|sub\.? esp|onegai", RegexOptions.IgnoreCase)]
    private static partial Regex SpanishRegex();

    // Versiones para OTRO público: francés (VOSTFR/VF), portugués (legendado/
    // dublado), vietnamita, indonesio, alemán, italiano, y los canales
    // regionales de Crunchyroll que no son el latino.
    [GeneratedRegex(WordStart + @"(vostfr|vf|legendado|dublado|vietsub|sub indo|deutsch|ger sub|german sub|sub ita|crunchyroll (fr|de|brasil|br|it|ru|ar))" + WordEnd, RegexOptions.IgnoreCase)]
    private static partial Regex ForeignLanguageRegex();

    // Misma frontera CJK-segura: sin esto un "reaction" pegado a kanji se
    // colaba. Acá el efecto es puramente protector — solo rechaza MÁS.
    [GeneratedRegex(WordStart + @"(reaction|reacci[oó]n|review|rese[ñn]a|an[aá]lisis|analysis|explicado|explained|resumen|recap|amv|cosplay|theory|teor[ií]a|concept|fan[ -]?made|just dropped|breakdown|everything we know|ranked|ranking|top \d+)" + WordEnd, RegexOptions.IgnoreCase)]
    private static partial Regex FanContentRegex();

    // Distribuidores/estudios que suben los PV reales. La lista no necesita ser
    // exhaustiva: es solo un bonus — el título con "trailer/teaser" alcanza solo.
    //
    // Van TAMBIÉN las grafías japonesas: los canales oficiales japoneses casi
    // nunca escriben el nombre en alfabeto latino, y con la lista solo-latina el
    // PV oficial embebido en el artículo terminaba descartado. Caso real del
    // 6-sep-2026 (run 34055519423): el PV de "Tensei Kizoku, Kantei Skill de
    // Nariagaru" lo subió «isekai channel @バンダイナムコフィルムワークス»
    // —Bandai Namco Filmworks, el licenciante— y "bandai" no matcheaba contra
    // バンダイ, así que el reel salió como slideshow teniendo EL video al lado.
    [GeneratedRegex(
        @"aniplex|crunchyroll|toho|kadokawa|avex|toei|bandai|netflix|warner|pony canyon|" +
        @"king records|muse|ani-one|shueisha|kodansha|square enix|ufotable|mappa|wit studio|" +
        @"cloverworks|a-1 pictures|bones|kyoto animation|remow|tms|" +
        // Mismas casas en katakana/kanji + marcadores de canal oficial japonés
        @"アニプレックス|クランチロール|東宝|カドカワ|角川|エイベックス|東映|バンダイ|" +
        @"フィルムワークス|ネットフリックス|ワーナー|ポニーキャニオン|キングレコード|" +
        @"集英社|講談社|小学館|スクウェア・エニックス|ウィットスタジオ|クローバーワークス|" +
        @"ボンズ|京都アニメーション|京アニ|トムス|ソニー|製作委員会|製作委員會",
        RegexOptions.IgnoreCase)]
    private static partial Regex OfficialChannelRegex();

    /// <summary>
    /// Valida que un video puntual (p. ej. el embebido en el artículo fuente)
    /// cumpla las MISMAS reglas que los resultados de búsqueda — en particular
    /// el requisito de español: kudasai suele embeber el PV japonés, y ese ya
    /// no sirve como tráiler. Devuelve el candidato (URL + duración) si pasa,
    /// null si no (→ se busca la versión latina, o slideshow). Con
    /// <paramref name="requireSpanish"/>=false y el <paramref name="kind"/>
    /// correspondiente, el mismo embebido puede rescatarse cuando el video ES
    /// la noticia (opening/corto: el idioma no aplica, solo se exige oficial).
    /// </summary>
    public async Task<TrailerCandidate?> ValidateAsync(
        string videoUrl, bool requireSpanish = true,
        NewsVideoKind kind = NewsVideoKind.Trailer,
        bool trustProvenance = false, CancellationToken ct = default)
    {
        var line = await RunYtDlpPrintAsync(
            $"--skip-download --print \"%(id)s{FieldSeparator}%(duration)s{FieldSeparator}%(title)s{FieldSeparator}%(channel)s\" " +
            CommonArgs(videoUrl) +
            $"--no-warnings --socket-timeout 20 \"{videoUrl}\"", ct);

        if (line is null) return null;

        if (trustProvenance)
        {
            var trusted = EvaluateEmbeddedByProvenance(videoUrl, line);
            if (trusted is null)
                logger.LogInformation(
                    "Video embebido descartado por duración o contenido fan: {Line}",
                    line.Length > 120 ? line[..120] : line);
            else
                logger.LogInformation(
                    "Video embebido aceptado por PROCEDENCIA ({Dur}s): {Url}",
                    trusted.DurationSeconds, videoUrl);
            return trusted;
        }

        var best = PickBestSearchResult([line], requireSpanish, kind);
        if (best is null)
        {
            logger.LogInformation(
                "Video embebido descartado como {Kind} (requireSpanish={Spanish}): {Line}",
                kind, requireSpanish, line.Length > 120 ? line[..120] : line);
            return null;
        }
        return new TrailerCandidate(videoUrl, best.Value.DurationSeconds);
    }

    /// <summary>
    /// El video EMBEBIDO en el artículo, juzgado por su procedencia en vez de por
    /// su título: lo eligió la redacción de la fuente para ESA noticia, así que la
    /// relevancia ya está dada. Mismo trato que el tweet embebido
    /// (<see cref="EvaluateExternalPost"/> con requireTrustSignal=false), que hasta
    /// ahora era el único que lo tenía pese a que el comentario decía lo contrario.
    ///
    /// Hace falta porque el gate por título no puede validar uploads japoneses:
    /// el canal va en katakana (バンダイナムコフィルムワークス), el título en
    /// japonés no matchea tokens romaji, y hasta la palabra del tipo falla —
    /// "PV第2弾" no da frontera de palabra para <c>\bpv\b</c> porque .NET cuenta
    /// los kanji como caracteres de palabra. Caso real 6-sep-2026.
    ///
    /// Se mantienen los DOS filtros que no dependen de reconocer el canal:
    /// duración de clip promocional y contenido fan. Solo se usa en la pasada
    /// relajada: con requireSpanish=true el gate sigue entero, porque ahí el
    /// objetivo es preferir la versión latina antes de conformarse con el PV
    /// japonés. Público estático para tests.
    /// </summary>
    public static TrailerCandidate? EvaluateEmbeddedByProvenance(string videoUrl, string printedLine)
    {
        var parts = printedLine.Split(FieldSeparator);
        if (parts.Length < 3) return null;

        double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var duration);
        var title = parts[2];

        // 5s..6min: material promocional real, no un episodio, compilado o live
        if (duration is < 5 or > 360) return null;
        // Reacciones, reviews, AMVs y demás: nunca, venga de donde venga
        if (FanContentRegex().IsMatch(title)) return null;

        return new TrailerCandidate(videoUrl, duration);
    }

    /// <summary>
    /// Valida un post de X/Twitter (u otra plataforma no-YouTube) como fuente
    /// del video de la noticia — el RESPALDO cuando la descarga de YouTube
    /// está bloqueada desde CI (18-jul-2026) pero X no bloquea a los runners.
    /// La URL viene de la IA con grounding: el print de metadata real vía
    /// yt-dlp es el anti-alucinación (URL inexistente → falla → null), y
    /// <see cref="EvaluateExternalPost"/> exige señal de confianza. Devuelve
    /// el candidato (URL + duración) o null.
    /// </summary>
    public async Task<TrailerCandidate?> ValidateOfficialPostAsync(
        string url, string subject, bool requireTrustSignal = true, CancellationToken ct = default)
    {
        // CommonArgs se saltea solo el extractor-args de youtube y el proxy: la
        // URL es de otra plataforma (X anda igual directo que por WARP).
        var line = await RunYtDlpPrintAsync(
            $"--skip-download --print \"%(id)s{FieldSeparator}%(duration)s{FieldSeparator}%(title)s{FieldSeparator}%(uploader)s\" " +
            CommonArgs(url) +
            $"--no-warnings --socket-timeout 20 \"{url}\"", ct);
        if (line is null)
        {
            logger.LogInformation("Post externo sin metadata (URL inválida o borrada): {Url}", url);
            return null;
        }

        var candidate = EvaluateExternalPost(url, line, subject, requireTrustSignal);
        if (candidate is null)
            logger.LogInformation("Post externo descartado como fuente de video: {Line}",
                line.Length > 140 ? line[..140] : line);
        else
            logger.LogInformation("Post externo validado como fuente de video ({Dur}s): {Url}",
                candidate.DurationSeconds, url);
        return candidate;
    }

    /// <summary>
    /// ¿El post externo (línea "id|~|duración|~|texto|~|uploader") da confianza
    /// como fuente del video? El gate de YouTube no aplica acá — la confianza
    /// la da la CUENTA, no el título: uploader de distribuidor/estudio oficial
    /// (OfficialChannelRegex) O mención de la obra en texto+uploader; duración
    /// de clip promocional; nunca contenido fan.
    /// <paramref name="requireTrustSignal"/>=false para el tweet EMBEBIDO en el
    /// artículo: la procedencia ya es la relevancia (mismo trato que el YouTube
    /// embebido — las cuentas de obra japonesas twittean en japonés y no
    /// matchean tokens romaji), pero duración y fan-content se exigen igual
    /// (muchos embeds son tweets de TEXTO del anuncio, sin video).
    /// Público estático para tests.
    /// </summary>
    public static TrailerCandidate? EvaluateExternalPost(
        string url, string printedLine, string subject, bool requireTrustSignal = true)
    {
        var parts = printedLine.Split(FieldSeparator);
        if (parts.Length < 4) return null;

        double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var duration);
        var title = parts[2];
        var uploader = parts[3];

        // 5s..6min: un clip promocional real (tweets de texto dan duración NA=0)
        if (duration is < 5 or > 360) return null;
        if (FanContentRegex().IsMatch(title)) return null;
        if (!requireTrustSignal) return new TrailerCandidate(url, duration);

        var official = OfficialChannelRegex().IsMatch(uploader.ToLowerInvariant());
        var subjectTokens = SignificantWords(subject).Select(Normalize).ToList();
        var mentionsObra = subjectTokens.Count > 0
            && MentionsSubject(subjectTokens, $"{title} {uploader}");

        return official || mentionsObra ? new TrailerCandidate(url, duration) : null;
    }

    /// <summary>
    /// Baja los subtítulos MANUALES en español de un video (es, es-419, es-ES…)
    /// como .vtt para quemarlos en el reel. Los subtítulos AUTOMÁTICOS
    /// (traducción por ASR) se ignoran a propósito: su calidad no da para un
    /// post publicado. Devuelve la ruta del .vtt o null; el caller limpia el
    /// directorio con <see cref="CleanUp"/>.
    /// </summary>
    public async Task<string?> DownloadSpanishSubtitlesAsync(string videoUrl, CancellationToken ct = default)
    {
        var workDir = Path.Join(Path.GetTempPath(), $"ig-subs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        var psi = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(settings.YtDlpPath) ? "yt-dlp" : settings.YtDlpPath,
            // --write-subs = SOLO subtítulos manuales (sin --write-auto-subs)
            Arguments =
                "--skip-download --write-subs --sub-langs \"es.*\" --sub-format vtt " +
                CommonArgs(videoUrl) +
                $"--no-warnings --socket-timeout 20 -P \"{workDir}\" -o subs \"{videoUrl}\"",
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        try
        {
            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Process.Start returned null");
            process.ErrorDataReceived += (_, _) => { };
            process.OutputDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* ya salió */ }
                catch (System.ComponentModel.Win32Exception) { /* best-effort */ }
                CleanUp(workDir);
                return null;
            }

            // es-419 (LATAM) primero si hay varias variantes
            var subs = Directory.GetFiles(workDir, "*.vtt")
                .OrderByDescending(f => f.Contains("es-419") ? 1 : 0)
                .FirstOrDefault();
            if (subs is null)
            {
                CleanUp(workDir);
                return null;
            }

            logger.LogInformation("Subtítulos en español encontrados para {Url}: {File}",
                videoUrl, Path.GetFileName(subs));
            return subs;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Descarga de subtítulos falló para {Url}", videoUrl);
            CleanUp(workDir);
            return null;
        }
    }

    /// <summary>Corre yt-dlp esperando UNA línea por stdout; null si falla.</summary>
    private async Task<string?> RunYtDlpPrintAsync(string arguments, CancellationToken ct) =>
        (await RunYtDlpLinesAsync(arguments, ct))?.FirstOrDefault();

    /// <summary>Corre yt-dlp y devuelve las líneas de stdout; null si falla.</summary>
    private async Task<string[]?> RunYtDlpLinesAsync(string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(settings.YtDlpPath) ? "yt-dlp" : settings.YtDlpPath,
            Arguments = arguments,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        try
        {
            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Process.Start returned null");

            var stdout = new StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* ya salió */ }
                catch (System.ComponentModel.Win32Exception) { /* best-effort */ }
                return null;
            }

            return process.ExitCode == 0
                ? stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "yt-dlp print falló");
            return null;
        }
    }

    /// <summary>
    /// Proxy de salida para los comandos de yt-dlp que van A YOUTUBE. YouTube
    /// bloquea por IP a los runners de GitHub (confirmado jul-2026: 21/21
    /// configuraciones cliente×cookies fallaron con el bot-check); el workflow
    /// levanta Cloudflare WARP (wgcf + wireproxy → SOCKS5 local) y pasa la URL
    /// acá. Vacío = directo.
    ///
    /// NO se aplica al resto de las plataformas: bilibili le responde HTTP 412
    /// (Precondition Failed) a las IPs de WARP y eso mató la última red en 5 de
    /// 13 corridas (18-21 ago-2026); X anda igual directo que por el túnel.
    /// </summary>
    private string ProxyArg(string? target) =>
        !string.IsNullOrWhiteSpace(settings.YtDlpProxy) && IsYouTube(target)
            ? $"--proxy \"{settings.YtDlpProxy}\" "
            : string.Empty;

    /// <summary>
    /// ¿El comando apunta a YouTube? <paramref name="target"/> es la URL del
    /// video o el prefijo de búsqueda ("ytsearch" / "bilisearch"). Público
    /// estático para tests.
    /// </summary>
    public static bool IsYouTube(string? target) =>
        target is not null
        && (target.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)
            || target.Contains("youtu.be", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("ytsearch", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// --extractor-args del player_client, SOLO con uno configurado y destino
    /// YouTube. Vacío (el default desde ago-2026) = los clientes por defecto de
    /// yt-dlp, los únicos que bajan sin GVS PO token: forzar android_vr devuelve
    /// 403 (ver <see cref="InstagramSettings.YtDlpPlayerClients"/>).
    /// </summary>
    private string PlayerClientArg(string? target, string? overrideClients = null)
    {
        var clients = string.IsNullOrWhiteSpace(overrideClients)
            ? settings.YtDlpPlayerClients
            : overrideClients;
        return !string.IsNullOrWhiteSpace(clients) && IsYouTube(target)
            ? $"--extractor-args \"youtube:player_client={clients}\" "
            : string.Empty;
    }

    /// <summary>
    /// --js-runtimes: sin runtime JS, yt-dlp no resuelve el "n challenge" de
    /// YouTube y los clientes por defecto devuelven solo imágenes (extraer sin
    /// runtime quedó deprecado en ago-2026). Se repite una vez por runtime —
    /// yt-dlp rechaza la lista separada por comas.
    /// </summary>
    private string JsRuntimeArgs() =>
        string.Concat(settings.YtDlpJsRuntimes
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(runtime => $"--js-runtimes {runtime} "));

    /// <summary>
    /// --cookies, SOLO para YouTube y solo si el archivo existe. Es lo que
    /// destraba el bot-check "Sign in to confirm you're not a bot" cuando la IP
    /// de salida de WARP viene flagueada. Se limita a YouTube a propósito: las
    /// cookies de sesión no tienen por qué viajar a bilibili ni a X. Un path
    /// configurado pero inexistente hace que yt-dlp aborte, así que se chequea.
    /// </summary>
    private string CookiesArg(string? target)
    {
        if (string.IsNullOrWhiteSpace(settings.YtDlpCookiesPath) || !IsYouTube(target))
            return string.Empty;

        if (!CookiesUsable(settings.YtDlpCookiesPath, target))
        {
            logger.LogWarning("Cookies de YouTube configuradas pero el archivo no existe: {Path}",
                settings.YtDlpCookiesPath);
            return string.Empty;
        }
        return $"--cookies \"{settings.YtDlpCookiesPath}\" ";
    }

    /// <summary>
    /// ¿Corresponde mandar cookies en este comando? Path configurado + destino
    /// YouTube + archivo existente (un path configurado pero inexistente hace
    /// que yt-dlp aborte con error, así que sin archivo se corre sin cookies).
    /// Público estático para tests.
    /// </summary>
    public static bool CookiesUsable(string? cookiesPath, string? target) =>
        !string.IsNullOrWhiteSpace(cookiesPath)
        && IsYouTube(target)
        && File.Exists(cookiesPath);

    /// <summary>Flags comunes a todo comando de yt-dlp: cliente, runtime JS, cookies y proxy.</summary>
    private string CommonArgs(string? target, string? overrideClients = null) =>
        PlayerClientArg(target, overrideClients) + JsRuntimeArgs() + CookiesArg(target) + ProxyArg(target);

    /// <summary>Cuántos resultados planos se resuelven de a uno (cada uno es una llamada).</summary>
    private const int FlatResolveLimit = 4;

    /// <summary>
    /// Convierte resultados de búsqueda SIN metadata ("id|~|NA|~|NA|~|NA|~|url",
    /// lo único que da --flat-playlist fuera de YouTube) en líneas completas,
    /// resolviendo cada URL por separado. Se capa en <see cref="FlatResolveLimit"/>
    /// porque cada resolución es una llamada de ~2 s. Los que fallan se descartan.
    /// </summary>
    private async Task<string[]> ResolveFlatResultsAsync(string[] flatLines, CancellationToken ct)
    {
        var resolved = new List<string>();
        foreach (var line in flatLines.Take(FlatResolveLimit))
        {
            if (ct.IsCancellationRequested) break;

            var parts = line.Split(FieldSeparator);
            if (parts.Length < 5) continue;
            var url = parts[4].Trim();
            if (url.Length == 0 || url == "NA") continue;

            var full = await RunYtDlpPrintAsync(
                $"--skip-download --print \"%(id)s{FieldSeparator}%(duration)s{FieldSeparator}%(title)s{FieldSeparator}%(uploader)s\" " +
                CommonArgs(url) +
                $"--no-warnings --socket-timeout 20 \"{url}\"", ct);
            // La URL se pega acá y no en la plantilla del --print: un "%" dentro
            // de la URL lo tomaría yt-dlp como campo a interpolar.
            if (full is not null) resolved.Add($"{full}{FieldSeparator}{url}");
        }

        logger.LogInformation("Resultados de búsqueda resueltos con metadata real: {Count}/{Total}",
            resolved.Count, Math.Min(flatLines.Length, FlatResolveLimit));
        return [.. resolved];
    }

    /// <summary>Borra el directorio temporal del clip (llamar al terminar de usarlo).</summary>
    public static void CleanUp(string pathInsideWorkDir)
    {
        try
        {
            var dir = File.Exists(pathInsideWorkDir)
                ? Path.GetDirectoryName(pathInsideWorkDir)
                : pathInsideWorkDir;
            if (dir is not null && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (IOException) { /* best-effort */ }
        catch (UnauthorizedAccessException) { /* best-effort */ }
    }
}
