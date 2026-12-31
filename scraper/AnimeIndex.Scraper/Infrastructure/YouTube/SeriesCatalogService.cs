using System.Globalization;
using System.Text.RegularExpressions;
using AnimeIndex.Scraper.Infrastructure.AiRewrite;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.YouTube;

public sealed record CatalogOptions(
    string FfmpegPath = "ffmpeg",
    string FfprobePath = "ffprobe",
    string YtDlpCommand = "yt-dlp",
    int MaxCalls = 40,
    double CallSpacingSeconds = 7,
    int MaxShotsPerSource = 120,
    bool Redescribe = false);

/// <summary>
/// Arma el catálogo de planos de una serie (<c>--youtube-catalog</c>, en LOCAL:
/// YouTube bloquea yt-dlp en los runners):
///   1. propone el manifiesto de videos oficiales (canales verificados) para revisar;
///   2. baja cada video aprobado y lo corta en planos con la misma detección de
///      escenas del render (<c>gt(scene,0.3)</c>), sin repetir planos casi iguales;
///   3. describe los planos con Gemini Vision: una llamada por hoja de 6, con una
///      hoja del elenco de AniList (retrato + nombre) como referencia de quién es quién.
/// Todo queda en la carpeta del catálogo, FUERA del repo. Se puede cortar y volver a
/// correr: lo ya bajado, cortado o descripto no se repite (cuida la cuota gratis).
/// </summary>
public sealed partial class SeriesCatalogService(GeminiClient gemini, MentionImageService mentions, ILogger<SeriesCatalogService> logger)
{
    private static readonly string[] SearchQueries = ["{0} official trailer", "{0} teaser PV", "{0} opening ending", "{0} music video"];

    /// <summary>
    /// Busca en YouTube videos oficiales de la serie (solo canales verificados, hasta
    /// 6 min) y devuelve un manifiesto SIN aprobar para revisar a mano.
    /// </summary>
    public async Task<CatalogManifest> ProposeAsync(string series, CatalogOptions opt, string workDir, CancellationToken ct)
    {
        var manifest = new CatalogManifest { Series = series };
        var parts = opt.YtDlpCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var q in SearchQueries)
        {
            string output;
            try
            {
                (output, _) = await VideoRenderService.RunFullAsync(parts[0], parts.Skip(1).Concat(
                [
                    "--skip-download", "--no-warnings", "--ignore-errors",
                    "--print", "%(id)s\t%(channel)s\t%(channel_is_verified)s\t%(duration)s\t%(title)s",
                    "--", $"ytsearch8:{string.Format(CultureInfo.InvariantCulture, q, series)}",
                ]), workDir, ct, TimeSpan.FromMinutes(5));
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning("Búsqueda «{Q}» falló: {Msg}", q, ex.Message.Length > 200 ? ex.Message[..200] : ex.Message);
                continue;
            }
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (ParseSearchLine(line) is { } video && !manifest.Videos.Any(v => v.YouTube == video.YouTube))
                    manifest.Videos.Add(video);
        }
        AssignIds(manifest.Videos);
        return manifest;
    }

    /// <summary>
    /// Una línea de la búsqueda (id, canal, verificado, duración, título) → video
    /// candidato. Null si el canal no está verificado o dura más de 6 min. Público para tests.
    /// </summary>
    public static CatalogVideo? ParseSearchLine(string line)
    {
        var f = line.Split('\t');
        if (f.Length < 5 || !CatalogVideo.IsValidYouTubeId(f[0])) return null;
        if (!f[2].Equals("True", StringComparison.OrdinalIgnoreCase)) return null;
        if (!double.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) || secs is < 15 or > 360) return null;
        var title = string.Join('\t', f.Skip(4));
        return new CatalogVideo { YouTube = f[0], Channel = f[1], Title = title, Kind = GuessKind(title), Season = GuessSeason(title) };
    }

    /// <summary>Tipo por el título: "Opening" → opening, "Music Video" → mv, "PV" → pv… Público para tests.</summary>
    public static string GuessKind(string title)
    {
        var t = title.ToLowerInvariant();
        if (Regex.IsMatch(t, @"\b(opening|op\d*)\b")) return "opening";
        if (Regex.IsMatch(t, @"\b(ending|ed\d*)\b")) return "ending";
        if (Regex.IsMatch(t, @"music video|\bmv\b|videoclip")) return "mv";
        if (Regex.IsMatch(t, @"\bteaser\b")) return "teaser";
        if (Regex.IsMatch(t, @"\bpv\b|promotional video")) return "pv";
        if (Regex.IsMatch(t, @"\btrailer\b|tráiler")) return "trailer";
        return "clip";
    }

    /// <summary>"Season 2", "2nd Season", "Temporada 2" → 2; si no dice, null. Público para tests.</summary>
    public static int? GuessSeason(string title)
    {
        var m = Regex.Match(title, @"(?:season|temporada|part)\s*(\d+)|(\d+)(?:st|nd|rd|th)\s+season", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>Ids únicos "s2-trailer", "s2-trailer-2", "mv"… para los que no traen. Público para tests.</summary>
    public static void AssignIds(IList<CatalogVideo> videos)
    {
        var taken = new HashSet<string>(videos.Where(v => v.Id.Length > 0).Select(v => v.Id));
        foreach (var v in videos.Where(v => v.Id.Length == 0))
        {
            var stem = (v.Season is { } s ? $"s{s}-" : "") + v.Kind;
            var id = stem;
            for (var n = 2; !taken.Add(id); n++) id = $"{stem}-{n}";
            v.Id = id;
        }
    }

    /// <summary>
    /// Baja, corta y describe. <paramref name="dir"/> es la carpeta del catálogo (fuera
    /// del repo). Devuelve el catálogo guardado; los planos que no se llegaron a
    /// describir (cuota, <see cref="CatalogOptions.MaxCalls"/>) quedan para la próxima corrida.
    /// </summary>
    public async Task<SeriesCatalog> BuildAsync(CatalogManifest manifest, string dir, CatalogOptions opt, CancellationToken ct)
    {
        if (!manifest.Approved)
            throw new InvalidOperationException("El manifiesto no está aprobado: revisalo y poné \"approved\": true");
        dir = Path.GetFullPath(dir);
        foreach (var sub in new[] { "videos", "frames", "sheets" }) Directory.CreateDirectory(Path.Combine(dir, sub));
        var catalog = File.Exists(Path.Combine(dir, SeriesCatalog.FileName)) ? SeriesCatalog.Load(dir) : new SeriesCatalog { Dir = dir };
        catalog.Series = manifest.Series;

        if (catalog.Cast.Count == 0)
        {
            foreach (var (name, path) in await mentions.SeriesCastAsync(manifest.Series, dir, ct))
                catalog.Cast.Add(new CatalogCastMember { Name = name, Image = SeriesCatalog.Relative(dir, path) });
            logger.LogInformation("Elenco de AniList: {N} personajes", catalog.Cast.Count);
        }
        foreach (var name in manifest.Characters.Where(n => !catalog.Cast.Any(c => VideoRenderService.SameCharacter(c.Name, n))))
            catalog.Cast.Add(new CatalogCastMember { Name = name });
        // Los que no están en el elenco de la serie (una temporada nueva es otra ficha en
        // AniList): su retrato por nombre. Sin cara de referencia, Gemini los confunde.
        foreach (var (name, aliases) in manifest.Aliases)
            if (catalog.Cast.FirstOrDefault(c => VideoRenderService.SameCharacter(c.Name, name)) is { } named) named.Aliases = aliases;
        foreach (var member in catalog.Cast.Where(c => c.Image is null))
            if (await mentions.CharacterAsync(member.Name, dir, ct) is { } portrait)
                member.Image = SeriesCatalog.Relative(dir, portrait);

        foreach (var video in manifest.Videos)
        {
            if (!FootageSource.IsValidId(video.Id) || !video.HasValidSource)
            {
                logger.LogWarning("Video \"{Id}\" ({Url}) ignorado: id [a-z0-9-] e id de YouTube o página https válidos", video.Id, video.Url);
                continue;
            }
            if (catalog.Sources.FirstOrDefault(s => s.Id == video.Id) is { } known)
            {
                known.Notes = video.Notes;
                continue;
            }
            var source = await DownloadAsync(video, dir, opt, ct);
            if (source is null) continue;
            var cut = await CutAsync(catalog, source, opt, ct);
            catalog.Sources.Add(source);
            catalog.Shots.AddRange(cut);
            catalog.Save();
            logger.LogInformation("{Id} ({Kind}): {Secs:F0}s, {N} planos", source.Id, source.Kind, source.Duration, cut.Count);
        }

        // --redescribe: los planos (y sus ids) quedan, las descripciones se piden de nuevo.
        if (opt.Redescribe)
            foreach (var shot in catalog.Shots) shot.Desc = null;
        await DescribeAsync(catalog, opt, ct);
        catalog.Save();
        var described = catalog.Shots.Count(s => s.Desc is not null);
        logger.LogInformation("Catálogo {Dir}: {Shots} planos, {Described} descriptos, {Usable} usables",
            dir, catalog.Shots.Count, described, catalog.Usable.Count());
        return catalog;
    }

    private async Task<CatalogSource?> DownloadAsync(CatalogVideo video, string dir, CatalogOptions opt, CancellationToken ct)
    {
        var folder = Path.Combine(dir, "videos");
        string? Existing() => Directory.GetFiles(folder, $"{video.Id}.*").FirstOrDefault(f =>
            !f.EndsWith(".part", StringComparison.Ordinal) && !f.EndsWith(".ytdl", StringComparison.Ordinal));
        try
        {
            var path = Existing();
            if (path is null)
            {
                if (video.Page is not null) throw new InvalidOperationException($"falta videos/{video.Id}.mp4 (no se baja solo)");
                var parts = opt.YtDlpCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                await VideoRenderService.RunFullAsync(parts[0], parts.Skip(1).Concat(
                [
                    "-q", "--no-warnings", "--no-playlist",
                    "-f", "bv*[ext=mp4][height<=1080]/bv*[height<=1080]/best[height<=1080]",
                    "-o", $"{video.Id}.%(ext)s", "--", video.Url,
                ]), folder, ct, TimeSpan.FromMinutes(10));
                path = Existing() ?? throw new InvalidOperationException("yt-dlp no dejó el archivo");
            }
            var (probe, _) = await VideoRenderService.RunFullAsync(opt.FfprobePath,
                ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", path], folder, ct);
            return new CatalogSource
            {
                Id = video.Id, YouTube = video.YouTube, Kind = video.Kind, Season = video.Season,
                Label = Label(video), Notes = video.Notes, File = SeriesCatalog.Relative(dir, path),
                Duration = double.Parse(probe.Trim(), CultureInfo.InvariantCulture),
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or FormatException or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning("Sin video {Id} ({Url}): {Msg}", video.Id, video.Url, ex.Message.Length > 300 ? ex.Message[..300] : ex.Message);
            return null;
        }
    }

    /// <summary>"Tráiler T2 (Netflix)", "Videoclip (CD PROJEKT RED)".</summary>
    public static string Label(CatalogVideo v)
    {
        var kind = v.Kind switch
        {
            "trailer" => "Tráiler", "teaser" => "Teaser", "pv" => "PV", "mv" => "Videoclip",
            "opening" => "Opening", "ending" => "Ending", "game" => "Videojuego", "making" => "Detrás de escena", _ => "Clip",
        };
        return $"{kind}{(v.Season is { } s ? $" T{s}" : "")}{(v.Channel is { Length: > 0 } c ? $" ({c})" : "")}";
    }

    /// <summary>
    /// Planos de un video: cortes de escena de ffmpeg, tramos de
    /// <see cref="VideoRenderService.MinSegmentSeconds"/> o más, fotograma central. Un
    /// plano casi igual a otro del mismo video se descarta; igual a uno de otro video,
    /// comparte su momento (no se muestran los dos).
    /// </summary>
    private async Task<List<CatalogShot>> CutAsync(SeriesCatalog catalog, CatalogSource source, CatalogOptions opt, CancellationToken ct)
    {
        var path = catalog.PathOf(source.File);
        var (_, err) = await VideoRenderService.RunFullAsync(opt.FfmpegPath,
            ["-hide_banner", "-i", path, "-vf", "scale=320:-2,select='gt(scene,0.3)',showinfo", "-an", "-f", "null", "-"],
            catalog.Dir, ct, TimeSpan.FromMinutes(10));
        var cuts = new List<double> { 0 };
        cuts.AddRange(VideoRenderService.ShowInfoTime().Matches(err)
            .Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)));
        cuts.Add(source.Duration);

        var others = catalog.Shots.Select(s => (Shot: s, Sig: VideoRenderService.ImageSignature(catalog.PathOf(s.Still))))
            .Where(x => x.Sig is not null).ToList();
        var own = new List<float[]>();
        var shots = new List<CatalogShot>();
        var nextMoment = catalog.Shots.Count == 0 ? 0 : catalog.Shots.Max(s => s.Moment) + 1;
        foreach (var (a, b, cut) in Segments(cuts, VideoRenderService.MinSegmentSeconds))
        {
            if (shots.Count >= opt.MaxShotsPerSource) break;
            var id = SeriesCatalog.ShotId(source.Id, cut);
            var still = $"frames/{id}.jpg";
            var stillPath = catalog.PathOf(still);
            if (!File.Exists(stillPath))
                await VideoRenderService.RunFullAsync(opt.FfmpegPath,
                    ["-y", "-ss", ((a + b) / 2).ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
                     "-frames:v", "1", "-q:v", "2", stillPath], catalog.Dir, ct);
            var sig = VideoRenderService.ImageSignature(stillPath);
            if (sig is null || own.Any(k => VideoRenderService.SignatureDistance(k, sig) < VideoRenderService.SimilarSignature))
            {
                File.Delete(stillPath);
                continue;
            }
            own.Add(sig);
            var twin = others.FirstOrDefault(o => VideoRenderService.SignatureDistance(o.Sig!, sig) < VideoRenderService.SimilarSignature);
            shots.Add(new CatalogShot
            {
                Id = id, Source = source.Id, Start = Math.Round(a, 3), Length = Math.Round(b - a, 3), Still = still,
                Moment = twin.Shot?.Moment ?? nextMoment++,
            });
        }
        return shots;
    }

    /// <summary>
    /// Tramos entre cortes (inicio, fin, número de corte), con 0,15 s de margen a cada
    /// lado y de al menos <paramref name="minSeconds"/>. Público para tests.
    /// </summary>
    public static IEnumerable<(double Start, double End, int Cut)> Segments(IReadOnlyList<double> cuts, double minSeconds)
    {
        for (var i = 0; i + 1 < cuts.Count; i++)
        {
            var (a, b) = (cuts[i] + 0.15, cuts[i + 1] - 0.15);
            if (b - a >= minSeconds) yield return (a, b, i);
        }
    }

    private async Task DescribeAsync(SeriesCatalog catalog, CatalogOptions opt, CancellationToken ct)
    {
        var sheets = catalog.PendingSheets();
        if (sheets.Count == 0) return;
        var withImage = catalog.Cast.Where(c => c.Image is not null && File.Exists(catalog.PathOf(c.Image))).ToList();
        var castSheet = Path.Combine(catalog.Dir, "sheets", "cast.jpg");
        ContactSheet.RenderCast(withImage.Select(c => (c.Name, catalog.PathOf(c.Image!))).ToList(), castSheet);
        var castImage = new GeminiImage("image/jpeg", await File.ReadAllBytesAsync(castSheet, ct));
        var noPortrait = catalog.Cast.Where(c => !withImage.Contains(c)).Select(c => c.Name).ToList();

        logger.LogInformation("Describiendo {Sheets} hojas ({Shots} planos) con {Model}; tope {Max} llamadas",
            sheets.Count, sheets.Sum(s => s.Count), "Gemini Vision", opt.MaxCalls);
        var calls = 0;
        foreach (var sheet in sheets)
        {
            if (calls >= opt.MaxCalls)
            {
                logger.LogWarning("Tope de {Max} llamadas: quedan hojas sin describir — volvé a correr el comando", opt.MaxCalls);
                break;
            }
            if (calls > 0) await Task.Delay(TimeSpan.FromSeconds(opt.CallSpacingSeconds), ct);
            calls++;
            var source = catalog.Sources.First(s => s.Id == sheet[0].Source);
            var file = Path.Combine(catalog.Dir, "sheets", $"{sheet[0].Id}.jpg");
            ContactSheet.Render(sheet.Select(s => catalog.PathOf(s.Still)).ToList(), file);
            var prompt = VisionPrompt(catalog.Series, source, sheet, withImage.Select(c => c.Name).ToList(), noPortrait);
            try
            {
                var result = await gemini.GenerateWithImagesAsync(VisionSystem, prompt,
                    [castImage, new GeminiImage("image/jpeg", await File.ReadAllBytesAsync(file, ct))], ct);
                var applied = catalog.ApplyDescriptions(sheet, ContactSheet.ParseDescriptions(result.Text, sheet.Count));
                catalog.Save();
                logger.LogInformation("Hoja {Id} ({Model}): {Applied}/{Count} planos descriptos",
                    sheet[0].Id, result.Model, applied, sheet.Count);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException or InvalidDataException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("Hoja {Id} sin describir: {Msg}", sheet[0].Id, ex.Message.Length > 300 ? ex.Message[..300] : ex.Message);
                if (ex.Message.Contains("(429)", StringComparison.Ordinal)) break; // sin cuota: no gastar más intentos
            }
        }
    }

    private const string VisionSystem = """
        Sos el catalogador de planos de un canal de YouTube sobre anime. Describís lo que se VE en cada plano,
        para que después un editor elija el plano que muestra lo que dice la narración. Respondés solo JSON.
        """;

    /// <summary>El pedido de una hoja. Público para tests.</summary>
    public static string VisionPrompt(string series, CatalogSource source, IReadOnlyList<CatalogShot> sheet,
        IReadOnlyList<string> castWithPortrait, IReadOnlyList<string> castWithoutPortrait) => $$"""
        Serie: {{series}}. Video oficial: {{source.Label ?? source.Kind}}.
        Imagen 1: el elenco de la serie (retrato oficial y nombre debajo).
        Imagen 2: {{sheet.Count}} planos de ese video, en orden, numerados del 1 al {{sheet.Count}} (número amarillo arriba a la izquierda).
        {{(castWithoutPortrait.Count > 0 ? $"Otros personajes de la serie sin retrato: {string.Join(", ", castWithoutPortrait)}." : "")}}
        {{(string.IsNullOrWhiteSpace(source.Notes) ? "" : $"QUIÉN ES QUIÉN EN ESTE VIDEO (esto manda sobre el parecido con los retratos): {source.Notes}")}}

        Para cada plano devolvé:
        - "n": su número.
        - "desc": una frase en español, concreta, de lo que se ve: quién hace qué, encuadre (primer plano, plano general,
          de espaldas) y lo que pasa. Nada de interpretaciones ni de lo que "simboliza".
        - "chars": los personajes que se ven, con el nombre EXACTO del elenco ({{string.Join(", ", castWithPortrait.Concat(castWithoutPortrait))}}).
          Solo si lo reconocés por la cara, el pelo o la ropa de su retrato; si dudás, no lo pongas. Lista vacía si no hay nadie reconocible.
        - "place": dónde (calle de noche, bar, quirófano, departamento…) o null.
        - "mood": una o dos palabras (tenso, triste, eufórico, romántico…).
        - "text": el texto que se lee en pantalla, tal cual (logos, títulos, créditos, subtítulos), o null.
        - "subs": "bottom" o "top" si hay subtítulos o un texto chico quemado en ese borde; si no, null.
          La marca de agua chica de una esquina (NETFLIX) NO cuenta.
        - "usable": false SOLO si el plano no muestra nada que sirva: título o logo que ocupa la pantalla, placa de
          texto, créditos, negro, un color liso, o tan borroso que no se entiende. Un plano con marca de agua en la
          esquina o con subtítulos abajo o arriba SÍ sirve: true.

        Formato: {"shots":[{"n":1,"desc":"…","chars":["…"],"place":"…","mood":"…","text":null,"subs":null,"usable":true}, …]}
        Un objeto por plano, los {{sheet.Count}}.
        """;
}
