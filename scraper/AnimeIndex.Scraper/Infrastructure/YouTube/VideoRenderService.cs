using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.YouTube;

/// <summary>
/// Opciones del render. Todo gratis: Edge TTS o Qwen3-TTS, Pollinations y FFmpeg.
/// Con <see cref="CloneRef"/> la voz sale de Qwen3-TTS imitando esa grabación
/// (necesita <see cref="CloneRefText"/>, su transcripción exacta); sin ella, Edge TTS.
/// </summary>
public sealed record VideoRenderOptions(
    string OutputDir,
    string Voice = "es-MX-JorgeNeural",
    string Rate = "+0%",
    string TtsCommand = "edge-tts",
    string FfmpegPath = "ffmpeg",
    string FfprobePath = "ffprobe",
    string? CloneRef = null,
    string? CloneRefText = null,
    string QwenModel = "1.7B",
    string PythonCommand = "python",
    string QwenBackend = "kaggle",
    string YtDlpCommand = "yt-dlp",
    string MatcherPython = "python",
    bool RequireWordTimes = false,
    double ShotSeconds = 3.5,
    double MusicVolume = VideoMusic.DefaultVolume,
    SeriesCatalog? Catalog = null,
    double VoiceTempo = 1.0)
{
    public bool UsesClonedVoice => !string.IsNullOrWhiteSpace(CloneRef);
}

/// <summary>Una toma del video: qué escena acompaña, su lugar dentro de la escena y cuándo va.</summary>
public sealed record VideoShot(int Scene, int Slot, double Start, double Duration);

/// <summary>De dónde sale la imagen de una toma.</summary>
public enum ShotSource { SceneImage, TrailerClip, TrailerStill, Portrait }


/// <summary>
/// <see cref="VideoPlan"/> → video.mp4 horizontal 1080p, con el ritmo de los
/// Shorts de teorías que funcionan (analizado el 24-nov-2026 sobre uno de
/// "El Psy-Kongroo": voz continua, micropausas de 0,12–0,28 s solo en las comas,
/// imagen que cambia cada 1–1,5 s SIN esperar a la voz, 36% clips del anime):
///
///   VOZ: una sola pista continua. Cada escena se recorta en los bordes y se une
///   a la siguiente conservando un poco de su silencio natural. La voz no se
///   procesa (el usuario probó EQ/compresión y prefirió el sonido original).
///
///   IMAGEN: independiente de la voz. Cada escena se parte en tomas de
///   ~<see cref="VideoRenderOptions.ShotSeconds"/> que rotan entre la imagen de
///   la escena (IA o arte oficial), clips cortos del tráiler oficial y
///   fotogramas del tráiler, con un flash blanco de 0,1 s en algunos cortes.
///
///   SUBTÍTULOS quemados con los tiempos del TTS (o estimados por frase).
///
/// El MP4 queda en la carpeta de salida para revisarlo; acá no se sube nada.
/// Imágenes (raw_NN.jpg) y tráiler ya bajados se reutilizan al re-renderizar.
/// </summary>
public sealed partial class VideoRenderService(
    IHttpClientFactory httpFactory,
    VisualSearchService visuals,
    MentionImageService mentions,
    ILogger<VideoRenderService> logger)
{
    private const int Fps = 30;

    /// <summary>Silencio entre escenas: el rango de las micropausas del Short de referencia.</summary>
    /// Desde el 26-nov-2026 es 0: la pausa la ponen los bordes naturales que deja
    /// <see cref="TrimVoiceArgs"/> (0,10 + 0,15 s con el aire de la voz). Rellenar con
    /// silencio digital hacía que ese aire se cortara y volviera en cada empalme (clicks).
    public const double SceneGapSeconds = 0;

    /// <summary>
    /// Pausa después de una escena con la voz clonada, según cómo termina: el párrafo de
    /// Qwen dejaba 0,15-0,30 s entre frases y sonaba acelerado (17-dic-2026: la grabación
    /// del usuario pausa 0,44 s después del saludo). Después de una pregunta, más: es el
    /// momento en que el espectador piensa. 18-dic-2026: 0,75/0,35 se oían largas; quedaron
    /// 0,5/0,22, las mismas que pone youtube/tts_shard.py entre frases de una escena. Público para tests.
    /// </summary>
    public static double PauseAfter(string narration)
    {
        var t = narration.TrimEnd().TrimEnd('"', '»', '”', ')');
        if (t.EndsWith('?')) return 0.5;
        if (t.EndsWith('.') || t.EndsWith('!') || t.EndsWith('…') || t.EndsWith(':')) return 0.22;
        return 0;
    }

    /// <summary>
    /// Filtro de una escena de la voz clonada: velocidad (atempo no cambia el tono) y un
    /// fundido de 40 ms en cada borde para que la pausa no corte el aire de la voz. Público para tests.
    /// </summary>
    public static string ClonedVoiceFilter(double tempo) =>
        (Math.Abs(tempo - 1) > 0.001 ? $"atempo={tempo.ToString("0.###", CultureInfo.InvariantCulture)}," : "") +
        "afade=t=in:d=0.04,areverse,afade=t=in:d=0.04,areverse";

    /// <summary>
    /// ¿Los párrafos ya traen el ritmo final? Todos o ninguno: mezclados, unas pausas se
    /// pondrían dos veces y otras ninguna. Público para tests.
    /// </summary>
    public static bool IsPaced(IEnumerable<string> blocks)
    {
        var flags = blocks.Select(json =>
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("paced", out var p) && p.ValueKind == JsonValueKind.True;
        }).Distinct().ToList();
        return flags.Count <= 1
            ? flags.Count == 1 && flags[0]
            : throw new InvalidOperationException("Hay párrafos de voz con ritmo y otros sin: pasarlos todos por youtube/voice_rhythm.py");
    }

    /// <summary>Colchón al final del video, después de la última frase.</summary>
    public const double EndTailSeconds = 1.0;

    /// <summary>
    /// Imagen limpia al final, sin voz ni subtítulos, para la pantalla final de
    /// YouTube (que pide entre 5 y 20 s en los últimos 20 s del video). Los
    /// elementos se cargan a mano en Studio: la API de YouTube no los expone.
    /// </summary>
    public const double EndScreenSeconds = 15.0;

    public async Task<string> RenderAsync(
        VideoPlan plan, VideoResearch? research, VideoRenderOptions opt, CancellationToken ct)
    {
        Directory.CreateDirectory(opt.OutputDir);
        var dir = Path.GetFullPath(opt.OutputDir);
        await File.WriteAllTextAsync(Path.Combine(dir, "plan.json"), plan.ToJson(), ct);

        var keyArt = await DownloadKeyArtAsync(research, dir, ct);
        var subtitles = new List<(string Srt, TimeSpan Offset)>();
        var keyArtTurn = 0;

        // El metraje (tráiler de AniList o las fuentes del plan) se baja y se corta
        // en paralelo con la voz.
        var footageJob = PrepareFootageAsync(plan, research, opt, dir, ct);

        // Pollinations da 1 imagen cada 45 s por IP: se generan en segundo plano,
        // en orden, mientras el loop hace voz y segmentos de las escenas previas.
        bool UsesKeyArt(VideoScene s) =>
            s.Visual.Equals("keyart", StringComparison.OrdinalIgnoreCase) && keyArt.Count > 0;
        var images = plan.Scenes
            .Select(_ => new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToList();
        // Tope de imágenes IA por video: a 1 cada 45 s, un video de 8 min con una
        // por escena tardaría ~45 min. Son el último recurso (la wiki va primero).
        var aiBudget = MaxAiImages;
        // Con tomas ancladas cada imagen IA la pide su toma ("ai: ..."): no se
        // genera una por escena.
        var anchored = plan.Scenes.Any(s => s.Shots is { Count: > 0 });
        var imageJob = Task.Run(async () =>
        {
            for (var i = 0; i < plan.Scenes.Count; i++)
            {
                try
                {
                    var wantsAi = !anchored && !UsesKeyArt(plan.Scenes[i]) && aiBudget > 0;
                    if (wantsAi) aiBudget--;
                    images[i].SetResult(!wantsAi
                        ? null
                        : await GenerateImageAsync(plan.Scenes[i], i, dir, (i + 1).ToString("00", CultureInfo.InvariantCulture), ct));
                }
                catch (Exception ex)
                {
                    images[i].SetException(ex);
                }
            }
        }, ct);

        // Voz clonada: todas las escenas de una, antes del loop (una llamada a la
        // GPU por escena; las ya generadas quedan en caché si se corta la cuota).
        // Generada por párrafos (tts_shard.py): se parte en escenas que, pegadas, dan el
        // párrafo exacto. No se les recorta ni funde nada.
        var continuous = opt.UsesClonedVoice && Directory.GetFiles(dir, "block_*.json").Length > 0;
        // Con el ritmo ya puesto (youtube/voice_rhythm.py) tampoco se agregan pausas ni se cambia la velocidad.
        var paced = continuous && IsPaced(Directory.GetFiles(dir, "block_*.json").Select(File.ReadAllText));
        if (continuous) await SplitVoiceBlocksAsync(plan, opt, dir, ct);
        else if (opt.UsesClonedVoice) await RunQwenTtsAsync(plan, opt, dir, ct);

        // ── 1. Voz: una pista continua ──────────────────────────────────────
        var voiceParts = new List<string>();
        var gaps = new List<double>();
        var spans = new List<double>();
        var elapsed = 0.0;
        for (var i = 0; i < plan.Scenes.Count; i++)
        {
            var scene = plan.Scenes[i];
            var n = (i + 1).ToString("00", CultureInfo.InvariantCulture);
            var rawAudio = Path.Combine(dir, opt.UsesClonedVoice ? $"scene_{n}.wav" : $"scene_{n}.mp3");
            var srt = Path.Combine(dir, $"scene_{n}.srt");
            // La voz lee el texto con el glosario de pronunciación aplicado; los
            // subtítulos siempre muestran la narración original.
            var speech = VideoPlan.ForSpeech(scene.Narration, plan.Pronunciations);
            if (!opt.UsesClonedVoice)
                await RunTtsAsync(opt, speech, rawAudio, srt, ct);

            // Sin el silencio que deja cada generación en los bordes: es lo que
            // hacía sonar "cortado" el cambio de escena.
            var voice = Path.Combine(dir, $"voice_{n}.wav");
            await RunAsync(opt.FfmpegPath, continuous
                ? ["-y", "-i", rawAudio, "-af", paced ? "anull" : ClonedVoiceFilter(opt.VoiceTempo), "-ar", "24000", "-ac", "1", "-c:a", "pcm_s16le", voice]
                : TrimVoiceArgs(rawAudio, voice), dir, ct);
            var seconds = await ProbeDurationAsync(opt, voice, ct);
            // Qwen no da tiempos; con Edge, si el glosario cambió el texto, su SRT
            // mostraría "Yuyutsu": en los dos casos se estima sobre la narración original.
            if (opt.UsesClonedVoice || speech != scene.Narration)
                await File.WriteAllTextAsync(srt, EstimateSrt(scene.Narration, seconds), ct);

            var gap = i == plan.Scenes.Count - 1 ? EndTailSeconds : continuous && !paced ? PauseAfter(scene.Narration) : SceneGapSeconds;
            subtitles.Add((await File.ReadAllTextAsync(srt, ct), TimeSpan.FromSeconds(elapsed)));
            voiceParts.Add(voice);
            gaps.Add(gap);
            spans.Add(seconds + gap);
            elapsed += seconds + gap;
        }
        // La pantalla final va después de la última escena: la voz se estira con
        // silencio, pero no entra en spans (sus tomas son aparte, ver más abajo).
        var spokenEnd = elapsed;
        gaps[^1] += EndScreenSeconds;
        elapsed += EndScreenSeconds;
        // Unida en código, muestra por muestra (ver AudioMix): el concat de ffmpeg
        // no es el lugar donde pueda perderse una palabra.
        var voiceTrack = AudioMix.Join(voiceParts.Select(PcmAudio.Read).ToList(), gaps);
        voiceTrack.Write(Path.Combine(dir, "voice.wav"));
        if (Math.Abs(voiceTrack.Seconds - elapsed) > 0.05)
            throw new InvalidOperationException($"La voz unida dura {voiceTrack.Seconds:F2}s y debería durar {elapsed:F2}s");
        logger.LogInformation("Voz continua: {Scenes} escenas, {Secs:F1}s + {End:F0}s de pantalla final",
            plan.Scenes.Count, spokenEnd, EndScreenSeconds);

        // ── 2. Imagen de cada escena → cuadro 1920x1080 ─────────────────────
        var frames = new List<string>();
        for (var i = 0; i < plan.Scenes.Count; i++)
        {
            var scene = plan.Scenes[i];
            var raw = UsesKeyArt(scene) ? keyArt[keyArtTurn++ % keyArt.Count] : await images[i].Task;
            raw ??= keyArt.Count > 0 ? keyArt[i % keyArt.Count] : null;
            // Con catálogo casi todo es metraje: alcanza con el primer cuadro (respaldo y pantalla final).
            if (opt.Catalog is not null && frames.Count > 0) { frames.Add(frames[0]); continue; }
            var frame = Path.Combine(dir, $"frame_{(i + 1).ToString("00", CultureInfo.InvariantCulture)}.jpg");
            await RunAsync(opt.FfmpegPath, FrameArgs(raw, frame,
                isAiImage: raw is not null && Path.GetFileName(raw).StartsWith("raw_", StringComparison.Ordinal)), dir, ct);
            frames.Add(frame);
        }
        await imageJob;
        var footage = await footageJob;

        // ── 3. Tomas ───────────────────────────────────────────────────────
        // Con "shots" en el plan, cada toma arranca cuando la voz DICE sus
        // palabras; sin ellos (planes viejos), tomas de duración fija.
        var words = new List<(string Word, double Start, double End)>(); // lo que se lee en pantalla
        var popTimes = new List<(PopSpec Pop, int Scene, double At)>(); // carteles encima del metraje
        PopPlanner.ClearBehind(plan);
        var shots = anchored
            ? await PlanAnchoredAsync(plan, voiceParts, spans, gaps, words, popTimes, opt, dir, ct)
            : PlanShots(spans, opt.ShotSeconds);
        var shotFiles = new List<string>();
        // De qué fuentes sale el metraje de cada escena, y qué ya se presentó: lo
        // que se vuelve a nombrar va con metraje (ver director.md).
        var routes = FootageRouter.Route(plan, FootageSources(plan, footage));
        var intro = IntroductionLedger.Apply(plan);
        var catalog = opt.Catalog;
        var director = DirectorReport(plan, routes, intro);
        if (catalog is not null)
        {
            // Con catálogo, el reporte arranca con lo que eligió el director (frase →
            // plano con su descripción, huecos); después, cada toma con su tiempo.
            director = new StringBuilder(ShotDirector.Report(plan, catalog)).Append("\n## Tomas\n\n```\n");
            foreach (var spec in intro.Specs.SelectMany(s => s).OfType<ShotReference>().Where(r => r.Kind == ShotKind.Plano))
                footage.Reserved.Add(spec.Value);
        }
        var focus = catalog is null ? null : new ShotFocus(plan, catalog);
        FootagePick? lastPick = null; // último plano mostrado: la continuación sigue desde ahí
        var lastWasPlano = false;
        // Con catálogo las tomas no se renderizan una por una: van a la línea de tiempo
        // que monta Scripts/edit.py (cámara, transiciones, color, textos animados).
        var timeline = new List<EditShot>();
        using var cutouts = new CutoutCache(httpFactory, logger, Path.Combine(dir, "mentions"));
        string? lastPortrait = null;
        var counts = new Dictionary<ShotSource, int>();
        var matched = 0;
        var aiLeft = new[] { MaxAiImages }; // imágenes IA que piden las tomas "ai: ..."
        // Qué fotograma de los videos oficiales muestra cada descripción del storyboard.
        // Y en qué planos aparece cada personaje que se vuelve a nombrar.
        // Con catálogo no hace falta CLIP: el director ya eligió los planos por lo que muestran.
        var faces = footage.IsEmpty || catalog is not null ? [] : await CastFacesAsync(plan, intro, dir, ct);
        var matches = footage.IsEmpty || catalog is not null ? [] : await MatchFramesAsync(plan, footage, faces, opt, dir, ct);
        for (var k = 0; k < shots.Count; k++)
        {
            var shot = shots[k];
            footage.Now = shot.Start;
            var startFrame = (int)Math.Round(shot.Start * Fps);
            var frameCount = Math.Max(1, (int)Math.Round((shot.Start + shot.Duration) * Fps) - startFrame);
            var flash = k > 0 && k % 4 == 0; // flash blanco cada ~4 cortes, como la referencia
            var segments = footage.Stills.Count;
            var source = ChooseShotSource(shot, k, segments, segments);
            var group = routes[shot.Scene].Ids;

            // Lo que dice la toma manda. Si nombra a un personaje: su retrato
            // oficial. Si describe una imagen: el plano de los videos oficiales que
            // CLIP encontró más parecido (como clip si dura lo suficiente), de la
            // fuente de lo que se está contando.
            string? portrait = null;
            FootagePick? pick = null;
            var resolved = false;
            var gentle = false;
            string? query;
            string? seen = null; // personaje nombrado otra vez que aparece en el plano elegido
            var repeated = false; // su imagen otra vez: no hubo plano nuevo donde aparezca
            string? continued = null; // la frase sigue: continuación del plano anterior
            if (anchored)
            {
                // Lo ya presentado y el relleno (Slot -1) van con metraje.
                var spec = shot.Slot >= 0 && shot.Slot < intro.Specs[shot.Scene].Count ? intro.Specs[shot.Scene][shot.Slot] : null;
                source = k % 2 == 0 ? ShotSource.TrailerClip : ShotSource.TrailerStill;
                if (footage.IsEmpty) source = ShotSource.SceneImage;
                query = spec is { Kind: ShotKind.Scene, Value.Length: > 0 } ? spec.Value : null;
                if (spec is { Kind: ShotKind.Plano })
                {
                    // El plano que eligió el director para esta frase.
                    pick = footage.PickShot(spec.Value, shot.Duration);
                    if (pick is not null)
                    {
                        source = pick.AsClip ? ShotSource.TrailerClip : ShotSource.TrailerStill;
                        resolved = true;
                    }
                    else logger.LogWarning("Toma {K}: el plano {Id} no está en el metraje del catálogo", k + 1, spec.Value);
                }
                else if (catalog is not null && spec is null && (lastWasPlano ? lastPick : null) is { } previous)
                {
                    // Relleno con director: la frase sigue. El plano siguiente del mismo
                    // video (la misma escena del tráiler) o el mismo plano con otro
                    // movimiento; nunca uno cualquiera.
                    var following = false;
                    // Tomas revisadas a mano: sigue la misma, con otro encuadre. Nada que nadie eligió.
                    pick = plan.ShotsReviewed ? Reframed(previous) : PickRelated(footage, catalog, focus!, shot, previous, out following);
                    continued = following ? $"continúa {previous.Segment.Id}" : pick?.Again == true ? "vuelve, con otro encuadre" : "continúa: otro plano del tema";
                    pick ??= previous with { AsClip = false };
                    source = pick.AsClip ? ShotSource.TrailerClip : ShotSource.TrailerStill;
                    resolved = true;
                }
                else if (catalog is not null && (spec is null || spec.Kind is ShotKind.Card or ShotKind.Scene or ShotKind.KeyArt or ShotKind.Ai))
                {
                    // Un dato no es una placa quieta: va animado encima de un plano del tema.
                    // Con tomas revisadas, el fondo del dato es el plano que sigue en la escena (o el que venía).
                    pick = !plan.ShotsReviewed ? PickRelated(footage, catalog, focus!, shot, lastPick, out _)
                        : NextPlano(intro.Specs[shot.Scene], shot.Slot) is { } next ? footage.PickShot(next, shot.Duration)
                        : lastPick is null ? null : Reframed(lastPick);
                    if (pick is not null)
                    {
                        source = pick.AsClip ? ShotSource.TrailerClip : ShotSource.TrailerStill;
                        resolved = true;
                        continued = spec is null ? "relleno" : IntroductionLedger.Describe(spec);
                    }
                }
                else if (spec is { Again: true })
                {
                    // Ya presentado: un plano NUEVO donde aparezca (de cualquier fuente,
                    // no solo la de la escena); si no hay, su imagen otra vez, con
                    // movimiento. Nunca un plano cualquiera.
                    if (spec.Kind == ShotKind.Character)
                        foreach (var name in spec.Names)
                            if (matches.TryGetValue(FaceKey(name), out var ranked)
                                && footage.PickMatched(ranked, [], MinCastMargin, shot.Duration) is { } found)
                            {
                                pick = found;
                                source = found.AsClip ? ShotSource.TrailerClip : ShotSource.TrailerStill;
                                resolved = true;
                                seen = name;
                                break;
                            }
                    if (!resolved && await MentionFrameAsync(spec with { Again = false }, keyArt, dir, opt, aiLeft, ct) is { } again)
                    {
                        portrait = again;
                        source = ShotSource.Portrait;
                        resolved = true;
                        lastPortrait = again;
                        repeated = true; // con paneo (gentle = false): no se ve igual que la primera vez
                    }
                    if (!resolved) logger.LogWarning("Toma {K}: sin plano ni imagen para \"{Show}\" — va un clip", k + 1, IntroductionLedger.Describe(spec));
                }
                else if (spec is { Kind: not ShotKind.Scene })
                {
                    portrait = await MentionFrameAsync(spec, keyArt, dir, opt, aiLeft, ct);
                    if (portrait is not null)
                    {
                        source = ShotSource.Portrait;
                        resolved = true;
                        // placas, logos, pósters y retratos: sin paneos que corten el texto.
                        // Una imagen sin texto ("image:") sí se mueve: no es un cuadro quieto.
                        gentle = spec.Kind != ShotKind.Image;
                        lastPortrait = portrait;
                    }
                    else logger.LogWarning("Toma {K}: sin imagen para \"{Show}\" — va un clip", k + 1, IntroductionLedger.Describe(spec));
                }
            }
            else
            {
                var queries = plan.Scenes[shot.Scene].VisualQueries;
                query = queries is { Count: > 0 } ? queries[shot.Slot % queries.Count] : null;
            }
            if (!resolved && query is not null)
            {
                portrait = anchored ? null : await PickPortraitAsync(query, lastPortrait, dir, opt, ct);
                if (portrait is not null)
                {
                    source = ShotSource.Portrait;
                    lastPortrait = portrait;
                    resolved = true;
                }
                else if (matches.TryGetValue(query, out var ranked)
                         && footage.PickMatched(ranked, group, MinFrameMatch, shot.Duration) is { } best)
                {
                    pick = best;
                    source = best.AsClip ? ShotSource.TrailerClip : ShotSource.TrailerStill;
                    resolved = true;
                    matched++;
                }
            }

            // Sin coincidencia: el siguiente plano sin usar de la fuente de la
            // escena. Un clip sirve si cubre al menos el 60% de la toma (el resto con
            // cámara lenta); si no, su fotograma. Un plano usado como clip tampoco
            // vuelve como fotograma (ni desde otra fuente que lo repita).
            if (!resolved && source is ShotSource.TrailerClip or ShotSource.TrailerStill)
            {
                pick = footage.PickFiller(group, source == ShotSource.TrailerClip, shot.Duration);
                source = pick is null ? ShotSource.SceneImage
                    : pick.AsClip ? ShotSource.TrailerClip : ShotSource.TrailerStill;
            }
            counts[source] = counts.GetValueOrDefault(source) + 1;
            director.Append(CultureInfo.InvariantCulture, $"{k + 1,3} {shot.Start,7:F2}s  esc {shot.Scene + 1,2}  ");
            director.AppendLine(source switch
            {
                ShotSource.TrailerClip or ShotSource.TrailerStill when pick!.Segment.Id is { } id =>
                    $"{id} {(pick.AsClip ? "clip" : "fotograma")}{(continued is not null ? $" ({continued})" : "")}" +
                    (catalog?.Find(id)?.Desc is { } desc ? $" — {desc}" : ""),
                ShotSource.TrailerClip or ShotSource.TrailerStill =>
                    $"{pick!.Pool.Id} @{pick.Segment.Time:F1}s {(pick.AsClip ? "clip" : "fotograma")}" +
                    (seen is not null ? $" ← aparece «{seen}»" : query is not null && resolved ? $" ← CLIP «{query}»" : ""),
                ShotSource.Portrait => Path.GetFileName(portrait) + (repeated ? " (otra vez: sin plano nuevo donde aparezca)" : "")
                                       + (continued is not null ? $" ({continued})" : ""),
                _ => "imagen de la escena",
            });
            lastWasPlano = source is ShotSource.TrailerClip or ShotSource.TrailerStill && pick is not null;
            if (lastWasPlano) lastPick = pick;
            if (catalog is not null)
            {
                // Por escena, no por posición: cambiar una toma no obliga a montar de nuevo todo lo que sigue.
                int Seed() => shot.Scene * 97 + timeline.Count(x => x.Scene == shot.Scene) * 7 + 3;
                var spec = shot.Slot >= 0 && shot.Slot < intro.Specs[shot.Scene].Count ? intro.Specs[shot.Scene][shot.Slot] : null;
                var entry = await EditShotAsync(shot, frameCount, Seed(), source, pick, portrait ?? frames[shot.Scene], spec, catalog, keyArt,
                    plan.Scenes[shot.Scene].Narration, cutouts, dir, ct);
                timeline.Add(entry);
                // Un plano corto no se congela: cuando se acaba, sigue el siguiente de la misma escena.
                while (entry is { Kind: "clip", Card: null } && pick is not null)
                {
                    var lasts = Math.Max(MinPieceFrames, (int)(pick.Length / (focus!.IsStory(shot.Scene) ? 0.65 : 0.8) * Fps));
                    footage.Seen(pick, Math.Min(pick.Length, entry.Frames / (double)Fps));
                    var rest = entry.Frames - lasts;
                    var story = plan.ShotsReviewed || focus.IsStory(shot.Scene);
                    if (rest < (story ? Math.Max(StoryHoldFrames, (int)(entry.Frames * 0.45)) : MinPieceFrames)) break;
                    // En una historia, lo que sigue es lo que pasa enseguida en el video o el mismo
                    // momento más de cerca: otro plano cualquiera se adelanta a lo que se cuenta.
                    var more = plan.ShotsReviewed ? Reframed(pick) : story
                        ? footage.PickFollowing(pick, rest / (double)Fps, window: 4, allowed: id => catalog.Find(id) is { } c && focus.Rank(shot.Scene, c) == ShotFocus.OnTopic)
                          ?? pick with { Offset = 0, Again = !pick.Again }
                        : PickRelated(footage, catalog, focus, shot with { Duration = rest / (double)Fps }, pick, out _);
                    if (more is null) break;
                    entry.Frames = lasts;
                    entry = await EditShotAsync(shot, rest, Seed(), ShotSource.TrailerClip, more, "", null, catalog, keyArt,
                        plan.Scenes[shot.Scene].Narration, cutouts, dir, ct);
                    timeline.Add(entry);
                    lastPick = pick = more;
                    director.Append(CultureInfo.InvariantCulture, $"        + {more.Segment.Id} — {catalog.Find(more.Segment.Id ?? "")?.Desc}\n");
                }
                continue;
            }

            var output = Path.Combine(dir, $"shot_{(k + 1).ToString("000", CultureInfo.InvariantCulture)}.mp4");
            var args = source switch
            {
                ShotSource.TrailerClip => ClipShotArgs(pick!.Pool.Path, pick.Segment.Start, frameCount, flash, output,
                    slowdown: Math.Max(1, shot.Duration / pick.Segment.Length)),
                ShotSource.TrailerStill => ImageShotArgs(pick!.Segment.Still, frameCount, k, flash, output),
                ShotSource.Portrait => ImageShotArgs(portrait!, frameCount, gentle ? 0 : k, flash, output, gentle),
                _ => ImageShotArgs(frames[shot.Scene], frameCount, k, flash, output),
            };
            await RunAsync(opt.FfmpegPath, args, dir, ct);
            shotFiles.Add(output);
        }
        logger.LogInformation("Tomas: {Total} ({Mix})", shots.Count,
            string.Join(", ", counts.Select(c => $"{c.Key}={c.Value}")));
        await File.WriteAllTextAsync(Path.Combine(dir, "director.md"), director.Append("```\n").ToString(), ct);
        logger.LogInformation("Dirección: {Changes} menciones ya presentadas pasan a metraje — ver director.md",
            intro.Changes.Count);

        if (timeline.Count > 0)
        {
            await OpeningAsync(timeline, plan, catalog!, keyArt, cutouts, dir, ct);
            EditTimeline.ChooseCuts(timeline, plan.Scenes.Select(s => s.Narration).ToList(), Fps);
            footage.Now = spokenEnd;
            var pops = await EditPopsAsync(plan, popTimes, spans, catalog!, keyArt, dir, ct);
            pops.Add(EndingPop(plan, await mentions.LogoAsync("Sheicob Anime", dir, ct), (int)Math.Round(spokenEnd * Fps), (int)Math.Round(elapsed * Fps)));
            Ending(timeline, footage, catalog!, plan, (int)Math.Round(elapsed * Fps));
            shotFiles.Add(await RunEditorAsync(timeline, pops, words, elapsed, plan, opt, dir, ct));
        }
        else
        {

        // Pantalla final: la imagen de portada quieta, desenfocada y oscurecida,
        // así los elementos de YouTube se leen encima. Sin voz ni subtítulos.
        var endScreen = Path.Combine(dir, "shot_end.mp4");
        var endFrames = (int)Math.Round(elapsed * Fps) - (int)Math.Round(spokenEnd * Fps);
        await RunAsync(opt.FfmpegPath, EndScreenArgs(frames[0], endFrames, endScreen), dir, ct);
        shotFiles.Add(endScreen);
        }

        // ── 4. Unir tomas + voz + subtítulos ───────────────────────────────
        await File.WriteAllLinesAsync(Path.Combine(dir, "shots.txt"),
            shotFiles.Select(s => $"file '{Path.GetFileName(s)}'"), ct);
        await RunAsync(opt.FfmpegPath,
            ["-y", "-f", "concat", "-safe", "0", "-i", "shots.txt", "-c", "copy", "visuals.mp4"], dir, ct);

        await File.WriteAllTextAsync(Path.Combine(dir, "subs.srt"), MergeSrt(subtitles), new UTF8Encoding(false), ct);
        var final = Path.Combine(dir, "video.mp4");
        var (musicBed, credits) = await PrepareMusicAsync(plan, MusicSections(plan, spans, elapsed), opt, dir, ct);
        var audio = await MixAudioAsync(musicBed, opt, elapsed, catalog is null ? null : spokenEnd - EndTailSeconds, dir, ct);
        await RunAsync(opt.FfmpegPath, FinalMuxArgs(audio, elapsed, animated: timeline.Count > 0), dir, ct, TimeSpan.FromHours(1));
        await CheckAudioGapsAsync(opt, final, dir, ct);

        var duration = TimeSpan.FromSeconds(elapsed);
        await File.WriteAllTextAsync(Path.Combine(dir, "youtube.txt"), Metadata(plan, duration, credits), ct);
        await RenderThumbnailsAsync(plan, keyArt, catalog, dir, ct);
        logger.LogInformation("Video listo: {Path} ({Duration:mm\\:ss})", final, duration);
        return final;
    }

    /// <summary>
    /// Baja 3 tracks del mood del plan y los une en music.wav (en el mux final va
    /// en loop si el video dura más). Devuelve null si está apagada o falla la
    /// descarga: el video sale igual, sin música. Los MP3 quedan en caché.
    /// </summary>
    private async Task<(string? Bed, IReadOnlyList<string> Credits)> PrepareMusicAsync(
        VideoPlan plan, IReadOnlyList<double>? sections, VideoRenderOptions opt, string dir, CancellationToken ct)
    {
        if (opt.MusicVolume <= 0) return (null, []);
        var tracks = VideoMusic.PickTracks(plan.Mood, plan.Title, count: sections?.Count ?? 3);
        if (sections is not null) tracks = sections.Select((_, i) => tracks[i % tracks.Count]).ToList();
        try
        {
            var http = httpFactory.CreateClient("youtube-research");
            var files = new List<(string Path, int StartSeconds)>();
            foreach (var t in tracks)
            {
                var file = Path.Combine(dir, $"music_{Regex.Replace(t.Title, @"[^\w]+", "_")}.mp3");
                if (!File.Exists(file))
                    await File.WriteAllBytesAsync(file, await http.GetByteArrayAsync(t.Url, ct), ct);
                files.Add((Path.GetFileName(file), t.StartSeconds));
            }
            await RunAsync(opt.FfmpegPath, VideoMusic.MusicBedArgs(files, "music.wav", sections), dir, ct);
            logger.LogInformation("Música ({Mood}): {Tracks}", plan.Mood ?? "dark",
                string.Join(" → ", tracks.Select(t => t.Title)));
            return ("music.wav", tracks.Select(t => t.Attribution).OfType<string>().Distinct().ToList());
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Sin música de fondo: {Msg}", ex.Message);
            return (null, []);
        }
    }

    /// <summary>
    /// Miniaturas estilo afiche (<see cref="ThumbnailPoster"/>) con planos del catálogo:
    /// thumbnail.jpg, thumbnail_b.jpg, thumbnail_c.jpg. False si el plan no trae ninguna válida.
    /// </summary>
    private async Task<bool> RenderPostersAsync(VideoPlan plan, SeriesCatalog catalog, string dir, CancellationToken ct)
    {
        var report = new StringBuilder();
        var opened = new Dictionary<string, ThumbnailImage>();
        AnimeCutout? cutout = null;
        try
        {
            cutout = await AnimeCutout.LoadAsync(httpFactory.CreateClient("youtube-research"), null, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
        {
            logger.LogWarning("Sin recorte para encuadrar la miniatura: {Msg}", ex.Message);
        }
        ThumbnailImage? Open(string? reference)
        {
            if (reference is null) return null;
            var (id, focus, zoom) = ThumbnailPlanner.ParseShot(reference);
            if ( catalog.Find(id) is not { } shot || !File.Exists(catalog.PathOf(shot.Still))) return null;
            if (opened.TryGetValue(reference, out var ready)) return ready;
            if (SkiaSharp.SKBitmap.Decode(catalog.PathOf(shot.Still)) is not { } bitmap) return null;
            return opened[reference] = new ThumbnailImage(bitmap, focus ?? (cutout is null ? 0.5f : AnimeCutout.FocusX(cutout, bitmap)), zoom);
        }
        var made = 0;
        using (cutout)
        {
            foreach (var p in (plan.Thumbnail?.Posters ?? []).Take(3))
            {
                var images = p.Shots.Select(Open).OfType<ThumbnailImage>().Take(2).ToList();
                if (images.Count == 0) { report.AppendLine($"sin planos válidos: {string.Join(", ", p.Shots)}"); continue; }
                SkiaSharp.SKColor? color = p.Color switch { "purple" => new(0x5A, 0x12, 0x9C), "blue" => new(0x10, 0x3C, 0xA8), _ => null };
                var file = made switch { 0 => "thumbnail.jpg", 1 => "thumbnail_b.jpg", _ => "thumbnail_c.jpg" };
                var result = ThumbnailPoster.Render(new PosterSpec(images, p.Kicker, p.Text, p.Ribbon, Open(p.Inset), color), Path.Combine(dir, file));
                report.AppendLine($"{file}: «{p.Kicker} {p.Text}» · mayúscula en el feed {result.FeedCapHeight:F1}px{(result.Ok ? "" : " · " + string.Join("; ", result.Warnings))}");
                made++;
            }
        }
        foreach (var i in opened.Values) i.Image.Dispose();
        if (made == 0) return false;
        await File.WriteAllTextAsync(Path.Combine(dir, "thumbnail_report.txt"), report.ToString(), ct);
        logger.LogInformation("Miniaturas estilo afiche: {N}\n{Report}", made, report.ToString().TrimEnd());
        return true;
    }

    /// <summary>Solo las miniaturas (modo --thumbnail-only: para iterar el diseño sin renderizar el video).</summary>
    public async Task RenderThumbnailsAsync(VideoPlan plan, VideoResearch? research, SeriesCatalog? catalog, string outputDir, CancellationToken ct)
    {
        Directory.CreateDirectory(outputDir);
        var dir = Path.GetFullPath(outputDir);
        await RenderThumbnailsAsync(plan, await DownloadKeyArtAsync(research, dir, ct), catalog, dir, ct);
    }

    /// <summary>
    /// Las variantes de miniatura (<see cref="ThumbnailPlanner"/>): fondo de arte
    /// oficial, personajes recortados con <see cref="AnimeCutout"/> y el gancho.
    /// Deja thumbnail_report.txt con los chequeos. Si algo falla, queda una miniatura
    /// sin personajes en vez de cortar el render.
    /// </summary>
    private async Task RenderThumbnailsAsync(VideoPlan plan, IReadOnlyList<string> keyArt, SeriesCatalog? catalog, string dir, CancellationToken ct)
    {
        if (catalog is not null && await RenderPostersAsync(plan, catalog, dir, ct)) return;
        var variants = ThumbnailPlanner.Variants(plan);
        var report = new StringBuilder();
        using var background = keyArt.Select(p => SkiaSharp.SKBitmap.Decode(p)).FirstOrDefault(b => b is not null);
        var subjects = new List<ThumbnailSubject>();
        try
        {
            var http = httpFactory.CreateClient("youtube-research");
            AnimeCutout? cutout = null;
            try
            {
                cutout = await AnimeCutout.LoadAsync(http, null, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException
                                           or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("Recorte de personajes no disponible ({Msg}): retratos enmarcados", ex.Message);
            }
            using (cutout)
            {
                foreach (var name in variants[0].Characters)
                {
                    // Primero AniList (retrato oficial); si no está (temporadas nuevas), la wiki,
                    // como las tomas "character:" del video.
                    string? raw = null;
                    if (visuals.FindCharacter(name) is { } candidate)
                    {
                        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(candidate.Url)))[..12];
                        raw = Path.Combine(dir, $"portrait_{hash}.img");
                        if (!File.Exists(raw))
                            await File.WriteAllBytesAsync(raw, await http.GetByteArrayAsync(candidate.Url, ct), ct);
                    }
                    raw ??= await mentions.CharacterAsync(name, dir, ct);
                    if (raw is null) { report.AppendLine($"personaje sin imagen: {name}"); continue; }
                    var bitmap = SkiaSharp.SKBitmap.Decode(raw);
                    if (bitmap is null) continue;
                    if (cutout is not null)
                    {
                        var (cut, coverage) = cutout.Cut(bitmap);
                        report.AppendLine($"{name}: recorte cubre {coverage:P0} de la imagen");
                        // Muy poco = no encontró al personaje; casi todo = no separó el fondo.
                        if (coverage is > 0.08 and < 0.92) { bitmap.Dispose(); subjects.Add(new(cut, true)); continue; }
                        cut.Dispose();
                    }
                    subjects.Add(new(bitmap, false));
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Personajes para la miniatura no disponibles: {Msg}", ex.Message);
        }

        try
        {
            foreach (var v in variants)
            {
                var result = ThumbnailRenderer.Render(new ThumbnailSpec(background, subjects, v.Text), Path.Combine(dir, v.File));
                // Si el texto no se lee en el feed, se prueba con las dos primeras palabras.
                if (!result.Ok && v.Text is { } text && text.Split(' ').Length > 2)
                    result = ThumbnailRenderer.Render(new ThumbnailSpec(background, subjects,
                        string.Join(' ', text.Split(' ').Take(2))), Path.Combine(dir, v.File));
                report.AppendLine($"{v.File}: {string.Join(" + ", v.Characters.DefaultIfEmpty("sin personajes"))} · " +
                    $"«{v.Text ?? "sin texto"}» · letra {result.FontSize:F0}px, mayúscula en el feed {result.FeedCapHeight:F1}px" +
                    (result.Ok ? "" : " · " + string.Join("; ", result.Warnings)));
            }
        }
        finally
        {
            foreach (var s in subjects) s.Image.Dispose();
        }
        await File.WriteAllTextAsync(Path.Combine(dir, "thumbnail_report.txt"), report.ToString(), ct);
        logger.LogInformation("Miniaturas: {Files}\n{Report}", string.Join(", ", variants.Select(v => v.File)), report.ToString().TrimEnd());
    }

    /// <summary>
    /// Audio final en WAV: voz (48 kHz estéreo) + música pareja + efectos, mezclados
    /// en código (<see cref="AudioMix"/>), y llevado a −14 LUFS con una
    /// ganancia fija y un limitador de picos. ffmpeg solo hace pasos de una entrada (remuestrear, recortar la
    /// música, medir el volumen); después de cada uno se verifica el largo.
    /// </summary>
    private async Task<string> MixAudioAsync(string? musicBed, VideoRenderOptions opt, double duration, double? voiceEnd, string dir, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var frames = (int)Math.Round(duration * 48000);
        await RunAsync(opt.FfmpegPath, ["-y", "-i", "voice.wav", "-ar", "48000", "-ac", "2", "-c:a", "pcm_s16le", "voice48.wav"], dir, ct);
        var voice = PcmAudio.Read(Path.Combine(dir, "voice48.wav"));
        if (Math.Abs(voice.Frames - frames) > 4800)
            throw new InvalidOperationException($"La voz a 48 kHz dura {voice.Seconds:F2}s y debería durar {duration:F2}s");
        voice = AudioMix.Fit(voice, frames);

        PcmAudio? music = null;
        if (musicBed is not null && opt.MusicVolume > 0)
        {
            await RunAsync(opt.FfmpegPath, ["-y", "-stream_loop", "-1", "-i", musicBed, "-t", duration.ToString("0.###", inv),
                "-af", VideoMusic.LevelFilter, "-ar", "48000", "-ac", "2", "-c:a", "pcm_s16le", "music_fit.wav"], dir, ct);
            music = AudioMix.Fit(PcmAudio.Read(Path.Combine(dir, "music_fit.wav")), frames);
        }
        // Música a volumen constante (ratio 1 = sin ducking).
        // En la pantalla final ya no hay voz: la música pasa al frente y cierra el video.
        var mix = music is null ? voice : AudioMix.Mix(voice, music, AudioMix.MusicGain(voice, music, opt.MusicVolume), ratio: 1, swellFrom: voiceEnd);
        var effects = Path.Combine(dir, "sfx.wav");
        if (File.Exists(effects)) mix = AudioMix.Add(mix, AudioMix.Fit(PcmAudio.Read(effects), frames));
        mix.Write(Path.Combine(dir, "mix.wav"));

        var (_, err) = await RunFullAsync(opt.FfmpegPath, AudioMix.LoudnessMeasureArgs("mix.wav"), dir, ct);
        var measured = AudioMix.ParseLoudness(err);
        var loudness = double.Parse(measured["input_i"], inv);
        var normalized = AudioMix.Limit(mix, AudioMix.TargetLufs - loudness);
        normalized.Write(Path.Combine(dir, "mix_norm.wav"));
        if (Math.Abs(normalized.Frames - frames) > 4800)
            throw new InvalidOperationException($"El audio normalizado dura {normalized.Seconds:F2}s y debería durar {duration:F2}s");
        logger.LogInformation("Audio: {In} LUFS → {Target} LUFS (pico {Tp} dBTP), {Secs:F1}s sin huecos",
            measured.GetValueOrDefault("input_i"), AudioMix.TargetLufs, measured.GetValueOrDefault("input_tp"), normalized.Seconds);
        return "mix_norm.wav";
    }

    /// <summary>
    /// El AAC del video no puede tener huecos de timestamps: cada hueco es voz
    /// que no suena. Si aparece alguno, el render falla en vez de entregar un
    /// video con palabras comidas.
    /// </summary>
    private async Task CheckAudioGapsAsync(VideoRenderOptions opt, string video, string dir, CancellationToken ct)
    {
        var csv = await RunAsync(opt.FfprobePath,
            ["-v", "error", "-select_streams", "a", "-show_entries", "packet=pts_time", "-of", "csv=p=0", video], dir, ct);
        var gaps = AudioMix.PtsGaps(AudioMix.ParsePts(csv));
        if (gaps.Count > 0)
            throw new InvalidOperationException(
                $"El audio del video tiene {gaps.Count} huecos ({gaps.Sum(g => g.To - g.From):F1}s): " +
                string.Join(", ", gaps.Take(5).Select(g => $"{g.From:F2}→{g.To:F2}")));
        logger.LogInformation("Audio del video verificado: sin huecos");
    }

    /// <summary>
    /// Mux final: tomas + subtítulos quemados + el audio ya mezclado (sin filtros
    /// de audio: solo se codifica). Rutas relativas a propósito: en Windows "C:"
    /// rompe el filtro de subtítulos. Público para tests.
    /// </summary>
    public static List<string> FinalMuxArgs(string audio, double duration, bool animated = false) =>
    [
        "-y", "-i", "visuals.mp4", "-i", audio,
        "-filter_complex", animated
            ? "[0:v]subtitles=subs.ass:fontsdir=fonts[vout]" // los arma Scripts/edit.py, de 2 a 4 palabras
            : "[0:v]subtitles=subs.srt:force_style='FontName=Arial,FontSize=15,Bold=1,Outline=2,Shadow=0,MarginV=28'[vout]",
        "-map", "[vout]", "-map", "1:a",
        "-t", duration.ToString("0.###", CultureInfo.InvariantCulture),
        "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", "video.mp4",
    ];

    /// <summary>Imágenes IA como máximo por video (Pollinations: 1 cada 45 s).</summary>
    public const int MaxAiImages = 10;

    /// <summary>Similitud CLIP mínima para aceptar un fotograma como "lo que se dice".</summary>
    public const float MinFrameMatch = 0.27f;

    /// <summary>
    /// Un plano muestra a un personaje si se parece a su retrato más que a cualquier
    /// otro retrato del elenco (margen &gt; 0; ver Scripts/frame_match.py). Medido el
    /// 27-nov-2026 con el tráiler de la T1 de Edgerunners contra el elenco de AniList
    /// (25 retratos): 3 de 3 planos aceptados correctos, pero encuentra pocos (3 de
    /// 19 planos claros de David y Lucy). Con un elenco de 4 la precisión caía a
    /// 0,3–0,5: por eso se compara contra el elenco entero de la serie.
    /// </summary>
    public const float MinCastMargin = 0f;

    private static string FaceKey(string name) => "face:" + name;

    /// <summary>
    /// Retratos de referencia para buscar en el metraje a los personajes que se
    /// vuelven a nombrar: el elenco de AniList de cada serie con póster en el plan,
    /// más el retrato de cada nombrado que no esté en ese elenco. Clave: el nombre
    /// tal como lo escribe el plan para los nombrados; el de AniList para el resto.
    /// </summary>
    private async Task<Dictionary<string, string>> CastFacesAsync(VideoPlan plan, IntroductionResult intro, string dir, CancellationToken ct)
    {
        var faces = new Dictionary<string, string>(StringComparer.Ordinal);
        var wanted = intro.Specs.SelectMany(s => s).OfType<ShotReference>()
            .Where(r => r is { Again: true, Kind: ShotKind.Character }).SelectMany(r => r.Names).Distinct().ToList();
        if (wanted.Count == 0) return faces;

        var series = plan.Scenes.SelectMany(s => s.Shots ?? []).Select(s => ShotReference.Parse(s.Show))
            .Where(r => r.Kind == ShotKind.Poster && r.Value.Length > 0).Select(r => r.Value)
            .DistinctBy(v => string.Join(' ', ShotTiming.Tokens(v))).Take(3).ToList();
        var cast = new List<(string Name, string Path)>();
        foreach (var s in series)
            foreach (var c in await mentions.SeriesCastAsync(s, dir, ct))
                if (!cast.Any(x => x.Path == c.Path)) cast.Add(c);

        foreach (var name in wanted)
        {
            var match = cast.FirstOrDefault(c => SameCharacter(name, c.Name));
            var path = match.Path ?? await mentions.CharacterAsync(name, dir, ct);
            if (path is not null) faces[name] = path;
        }
        foreach (var (name, path) in cast)
            if (!faces.ContainsValue(path)) faces.TryAdd(name, path);
        logger.LogInformation("Personajes nombrados otra vez: {Wanted} — {Found} con retrato, contra un elenco de {Cast}",
            wanted.Count, wanted.Count(faces.ContainsKey), faces.Count);
        return faces;
    }

    /// <summary>
    /// "David Martínez" = "David Martinez"; "Lucy Kushinada" = "Lucy" (AniList a veces
    /// guarda solo el nombre de pila): el mismo primer nombre y uno contiene al otro.
    /// Público para tests.
    /// </summary>
    public static bool SameCharacter(string a, string b)
    {
        var x = ShotTiming.Tokens(MentionImageService.WithoutAccents(a));
        var y = ShotTiming.Tokens(MentionImageService.WithoutAccents(b));
        if (x.Count == 0 || y.Count == 0 || x[0] != y[0]) return false;
        return x.All(y.Contains) || y.All(x.Contains);
    }

    /// <summary>
    /// Si la toma nombra a un personaje, su retrato oficial normalizado a
    /// 1920x1080 (fondo desenfocado: los retratos son verticales). No repite el
    /// mismo retrato en dos tomas seguidas. Null si la toma no es un personaje.
    /// </summary>
    private async Task<string?> PickPortraitAsync(string query, string? lastPortrait, string dir,
        VideoRenderOptions opt, CancellationToken ct)
    {
        var candidate = visuals.FindCharacter(query);
        if (candidate is null) return null;
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(candidate.Url)))[..12];
        var raw = Path.Combine(dir, $"portrait_{hash}.img");
        var frame = Path.Combine(dir, $"pframe_{hash}.jpg");
        if (frame == lastPortrait) return null;
        try
        {
            if (!File.Exists(raw))
                await File.WriteAllBytesAsync(raw, await httpFactory.CreateClient("youtube-research").GetByteArrayAsync(candidate.Url, ct), ct);
            if (!File.Exists(frame))
                await RunAsync(opt.FfmpegPath, FrameArgs(raw, frame, isAiImage: false), dir, ct);
            return frame;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            logger.LogWarning("Retrato de {Name} no disponible: {Msg}", candidate.Title, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Corre Scripts/frame_match.py (CLIP) con todas las descripciones visuales
    /// del storyboard contra los fotogramas del video fuente. Devuelve, por
    /// descripción, los fotogramas más parecidos (índice en el pool, puntaje).
    /// Si falla (sin torch, sin modelo), el video sigue con la rotación de siempre.
    /// </summary>
    private async Task<Dictionary<string, List<(int Index, float Score)>>> MatchFramesAsync(
        VideoPlan plan, FootageLibrary footage, IReadOnlyDictionary<string, string> faces,
        VideoRenderOptions opt, string dir, CancellationToken ct)
    {
        var queries = plan.Scenes.SelectMany(s => s.VisualQueries ?? [])
            .Where(q => visuals.FindCharacter(q) is null)
            .Concat(plan.Scenes.SelectMany(s => s.Shots ?? [])
                .Select(s => ShotReference.Parse(s.Show)).Where(r => r.Kind == ShotKind.Scene && r.Value.Length > 0).Select(r => r.Value))
            .Distinct().ToList();
        var result = new Dictionary<string, List<(int, float)>>();
        if (queries.Count == 0 && faces.Count == 0) return result;

        var job = Path.Combine(dir, "frame_match_job.json");
        var output = Path.Combine(dir, "frame_match.json");
        // Todos los puntajes (top = todos los fotogramas): después cada toma se queda
        // con los de la fuente de su escena.
        await File.WriteAllTextAsync(job, System.Text.Json.JsonSerializer.Serialize(
            new { frames = footage.Stills.Select(s => s.Segment.Still), queries, top = footage.Stills.Count, faces }), ct);
        try
        {
            var parts = opt.MatcherPython.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var script = Path.Combine(AppContext.BaseDirectory, "Scripts", "frame_match.py");
            await RunAsync(parts[0], parts.Skip(1).Concat(["-I", script, job, output]), dir, ct, TimeSpan.FromMinutes(15));
            using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(output, ct));
            foreach (var q in doc.RootElement.EnumerateObject())
                result[q.Name] = q.Value.EnumerateArray()
                    .Select(p => (p[0].GetInt32(), (float)p[1].GetDouble())).ToList();
            logger.LogInformation("CLIP: {Queries} descripciones contra {Frames} fotogramas del video fuente",
                queries.Count, footage.Stills.Count);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or System.Text.Json.JsonException)
        {
            logger.LogWarning("CLIP no disponible ({Msg}) — los clips van en rotación",
                ex.Message.Length > 300 ? ex.Message[..300] : ex.Message);
        }
        return result;
    }

    // ── Montaje dinámico (catálogo) ────────────────────────────────────────

    /// <summary>Con catálogo: lo más que dura una toma, y lo que dura cada relleno si la frase sigue.</summary>
    public const double EditMaxHoldSeconds = 3.8, EditFillerSeconds = 2.3;

    /// <summary>"Weak Kingsley y Avida Yang": cada uno aparece cuando se lo nombra, aunque sea menos de 1 s.</summary>
    public const double EditMinShotSeconds = 0.8;

    /// <summary>Lo que queda en pantalla el título de apertura.</summary>
    private const double HookSeconds = 2.6;

    /// <summary>Pedazo más corto que se llega a ver cuando una toma encadena dos planos (0,73 s).</summary>
    private const int MinPieceFrames = 22;

    /// <summary>Lo que se sostiene el último cuadro de un plano corto (con la cámara en movimiento) antes de cortar, en una historia.</summary>
    private const int StoryHoldFrames = 40;

    /// <summary>El plano sin usar que más tiene que ver con la frase (relleno, o fondo de un dato).</summary>
    /// <remarks>
    /// Nunca se va de tema (<see cref="ShotFocus"/>): el plano siguiente del mismo video, otro de
    /// las fuentes del tema, otro donde aparezca de quien se habla, uno del tema que ya salió (la
    /// parte que no se vio, o con otro encuadre) y recién ahí uno de la misma temporada.
    /// </remarks>
    private static FootagePick? PickRelated(FootageLibrary footage, SeriesCatalog catalog, ShotFocus focus, VideoShot shot, FootagePick? previous, out bool following)
    {
        var before = previous?.Segment.Id is { } p ? catalog.Find(p) : null;
        Func<string, double> Up(int worst) => id => catalog.Find(id) is { } c && focus.Rank(shot.Scene, c) <= worst
            ? focus.Score(shot.Scene, c, before) : double.NegativeInfinity;
        var pick = previous is null ? null : footage.PickFollowing(previous, shot.Duration,
            allowed: id => catalog.Find(id) is { } c && focus.Rank(shot.Scene, c) == ShotFocus.OnTopic);
        following = pick is not null;
        pick ??= footage.PickBest(Up(ShotFocus.OnTopic), shot.Duration);
        if (pick is null && focus.IsStory(shot.Scene)) pick = footage.PickAgain(Up(ShotFocus.OnTopic), shot.Duration, ShotFocus.AgainAfterSeconds);
        return pick ?? footage.PickBest(Up(ShotFocus.SameCharacters), shot.Duration)
            ?? footage.PickAgain(Up(ShotFocus.SameCharacters), shot.Duration, ShotFocus.AgainAfterSeconds)
            ?? footage.PickBest(Up(ShotFocus.SameWorld), shot.Duration)
            ?? footage.PickAgain(Up(ShotFocus.SameWorld), shot.Duration, 12);
    }

    /// <summary>El mismo plano desde el principio, con el otro encuadre: se lee como un corte, no como un cuadro congelado.</summary>
    public static FootagePick Reframed(FootagePick pick) => pick with { Offset = 0, Again = !pick.Again };

    /// <summary>El próximo plano que eligió el director en la escena, después de <paramref name="slot"/>. Público para tests.</summary>
    public static string? NextPlano(IReadOnlyList<ShotReference?> specs, int slot) =>
        specs.Skip(slot + 1).FirstOrDefault(s => s is { Kind: ShotKind.Plano })?.Value;

    /// <summary>Una toma ya resuelta → su entrada en la línea de tiempo del editor.</summary>
    private async Task<EditShot> EditShotAsync(VideoShot shot, int frameCount, int seed, ShotSource source, FootagePick? pick, string image,
        ShotReference? spec, SeriesCatalog catalog, IReadOnlyList<string> keyArt, string narration, CutoutCache cutouts, string dir, CancellationToken ct)
    {
        var item = new EditShot { Frames = frameCount, Scene = shot.Scene, Seed = seed, Past = EditTimeline.TalksAboutThePast(narration) };
        if (spec is { Kind: ShotKind.Card, Value.Length: > 0 }) item.Card = new EditCard(spec.Value, spec.Detail);
        if (source is ShotSource.TrailerClip or ShotSource.TrailerStill && pick is not null)
        {
            var info = pick.Segment.Id is { } id ? catalog.Find(id) : null;
            item.Path = pick.Pool.Path;
            item.Start = Math.Round(pick.Segment.Start + pick.Offset, 3);
            item.Length = Math.Round(pick.Length, 3);
            item.Again = pick.Again;
            item.Mood = info?.Mood;
            item.Subs = info?.Subs ?? (info is not null && catalog.HasBurnedSubs(info.Source) ? "bottom" : null);
            return item;
        }
        // Un personaje, una persona o un póster: recorte sobre un fondo con profundidad.
        if (spec is { Kind: ShotKind.Character or ShotKind.Photo or ShotKind.Poster } && spec.Names.Count == 1
            && await RawMentionImageAsync(spec, keyArt, dir, ct) is { } raw)
        {
            var name = spec.Names[0];
            var scenery = catalog.Usable.FirstOrDefault(s => s.Length > 1 && s.Chars.Any(c => SameCharacter(c, name)));
            item.Kind = "layer";
            item.Fg = spec.Kind == ShotKind.Character ? await cutouts.GetAsync(raw, ct) : raw;
            item.Bg = scenery is not null ? catalog.PathOf(scenery.Still) : keyArt.FirstOrDefault() ?? raw;
            item.Label = spec.Kind == ShotKind.Poster ? null : name;
            return item;
        }
        item.Kind = "image";
        item.Path = image;
        return item;
    }

    /// <summary>
    /// Los primeros segundos: el protagonista recortado, el fondo apagado y el título
    /// letra por letra. Es lo que decide si alguien se queda; un plano cualquiera del
    /// tráiler con el título encima no decía nada.
    /// </summary>
    private async Task OpeningAsync(List<EditShot> timeline, VideoPlan plan, SeriesCatalog catalog, IReadOnlyList<string> keyArt,
        CutoutCache cutouts, string dir, CancellationToken ct)
    {
        if (EditTimeline.HookLines(plan.Title) is not { Count: > 0 } hook) return;
        var first = timeline[0];
        while (first.Frames < HookSeconds * Fps && timeline.Count > 1)
        {
            first.Frames += timeline[1].Frames;
            timeline.RemoveAt(1);
        }
        first.Hook = hook;
        first.Card = null;
        first.Label = null;
        // Los dos personajes de la serie que más nombra el guion (con sus apodos).
        var spoken = plan.Scenes.SelectMany(s => ShotTiming.Tokens(s.Narration)).GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
        var heroes = catalog.Cast.Where(c => c.Image is not null)
            .Select(c => (Cast: c, Count: (c.Aliases ?? []).Append(c.Name).SelectMany(ShotTiming.Tokens).Distinct().Where(t => t.Length > 2).Sum(t => spoken.GetValueOrDefault(t))))
            .Where(x => x.Count > 2).OrderByDescending(x => x.Count).Take(2).Select(x => x.Cast).ToList();
        if (heroes.Count == 0) return;
        first.Kind = "layer";
        first.Path = null;
        first.Fg = await cutouts.GetAsync(catalog.PathOf(heroes[0].Image!), ct);
        first.Fg2 = heroes.Count > 1 ? await cutouts.GetAsync(catalog.PathOf(heroes[1].Image!), ct) : null;
        first.Bg = catalog.Usable.Where(s => s.Chars.Any(c => SameCharacter(c, heroes[0].Name))).OrderByDescending(s => s.Chars.Count).FirstOrDefault() is { } scene
            ? catalog.PathOf(scene.Still) : keyArt.FirstOrDefault() ?? first.Fg;
        first.Past = false;
    }

    /// <summary>
    /// Largo de cada tramo de música (s): cambia de tema donde empieza y termina una historia,
    /// no en cualquier lado. Null sin historias: los tracks van uno detrás del otro. Público para tests.
    /// </summary>
    public static List<double>? MusicSections(VideoPlan plan, IReadOnlyList<double> spans, double total)
    {
        double At(int scene) => spans.Take(Math.Min(scene, spans.Count)).Sum();
        var marks = (plan.Topics ?? []).Where(t => t.Story).SelectMany(t => new[] { At(t.From - 1), At(t.To) }).Order().ToList();
        var sections = new List<double>();
        var last = 0.0;
        foreach (var m in marks)
            if (m - last >= 30 && total - m >= 30) { sections.Add(m - last); last = m; }
        if (sections.Count == 0) return null;
        sections.Add(total - last);
        return sections;
    }

    /// <summary>Carteles del plan → con su imagen y sus cuadros. Uno sin imagen no sale.</summary>
    private async Task<List<EditPop>> EditPopsAsync(VideoPlan plan, IReadOnlyList<(PopSpec Pop, int Scene, double At)> times,
        IReadOnlyList<double> spans, SeriesCatalog catalog, IReadOnlyList<string> keyArt, string dir, CancellationToken ct)
    {
        var result = new List<EditPop>();
        var groups = times.GroupBy(t => t.Scene).OrderBy(g => g.Key).ToList();
        for (var g = 0; g < groups.Count; g++)
        {
            var ready = new List<(EditPop Pop, double At)>();
            foreach (var (pop, _, at) in groups[g].OrderBy(x => x.At))
            {
                if (PopReference.Parse(pop.Show) is not { } r) continue;
                Task<string?> Image(string kind, string value) => RawMentionImageAsync(ShotReference.Parse($"{kind}: {value}"), keyArt, dir, ct);
                var item = new EditPop { Kind = r.IsPicture ? "image" : r.Kind, Title = r.Value, Detail = r.Detail, Source = r.Source };
                if (r.IsPicture)
                {
                    item.Title = null;
                    item.Image = await Image(r.Kind, r.Value);
                    if (item.Image is null) { logger.LogWarning("Cartel sin imagen: \"{Show}\" (escena {Scene})", pop.Show, groups[g].Key + 1); continue; }
                    if (r.Kind == "logo") (item.Logo, item.Image) = (item.Image, null);
                }
                else
                {
                    // Panel: la portada de lo que se premia o se vende, y el logo del sitio que lo dice.
                    item.Image = r is { Kind: "count", Source: { } product } ? await Image("photo", product) : null;
                    item.Image ??= await Image("poster", catalog.Series) ?? keyArt.LastOrDefault();
                    if (r is { Kind: "score", Source: { } site }) item.Logo = await Image("logo", site);
                }
                ready.Add((item, at));
            }
            if (ready.Count == 0) continue;
            var sceneEnd = spans.Take(groups[g].Key + 1).Sum();
            var next = g + 1 < groups.Count ? groups[g + 1].Min(x => x.At) : double.PositiveInfinity;
            for (var k = 0; k < ready.Count; k++)
            {
                var (start, end) = PopPlanner.Window(ready[k].At, ready[^1].At, sceneEnd, next);
                (ready[k].Pop.Start, ready[k].Pop.Frames) = ((int)Math.Round(start * Fps), (int)Math.Round((end - start) * Fps));
                (ready[k].Pop.Slot, ready[k].Pop.Of) = (k, ready.Count);
                result.Add(ready[k].Pop);
            }
        }
        logger.LogInformation("Carteles: {N} de {Total} con imagen", result.Count, times.Count);
        return result;
    }

    /// <summary>Textos de la pantalla final: si el video cierra con una pregunta, invita a contestarla.</summary>
    private static EditPop EndingPop(VideoPlan plan, string? logo, int from, int to)
    {
        var asks = plan.Scenes[^1].Narration.Contains('?');
        return new EditPop
        {
            Kind = "end", Start = from, Frames = to - from, Title = asks ? "¿Tú qué crees?" : "Gracias por ver",
            Detail = asks ? "Te leo en los comentarios" : "Nos vemos en el próximo video",
            Logo = logo,
        };
    }

    /// <summary>
    /// La pantalla final no es una imagen quieta: siguen planos del tema principal del video,
    /// lentos y oscurecidos, con lugar para los elementos de YouTube encima.
    /// </summary>
    private static void Ending(List<EditShot> timeline, FootageLibrary footage, SeriesCatalog catalog, VideoPlan plan, int total)
    {
        var sources = (plan.Topics ?? []).OrderByDescending(t => t.Story).ThenByDescending(t => t.To - t.From).FirstOrDefault()?.Sources ?? [];
        var left = total - timeline.Sum(t => t.Frames);
        const int each = (int)(3.75 * Fps);
        double Score(string id) => catalog.Find(id) is { } s && (sources.Count == 0 || sources.Contains(s.Source))
            ? Math.Min(3, s.Length) + (s.Chars.Count > 0 ? 2 : 0) : double.NegativeInfinity;
        while (left > 0)
        {
            var frames = left < each * 3 / 2 ? left : each;
            var pick = footage.PickAgain(Score, frames / (double)Fps, 20) ?? footage.PickBest(Score, frames / (double)Fps)
                       ?? footage.PickAgain(_ => 0, frames / (double)Fps, 0);
            if (pick is null) { timeline[^1].Frames += left; return; }
            var info = catalog.Find(pick.Segment.Id ?? "");
            timeline.Add(new EditShot
            {
                Frames = frames, Cut = timeline[^1].End ? "cut" : "dip", Path = pick.Pool.Path, Start = Math.Round(pick.Segment.Start, 3),
                Length = Math.Round(pick.Segment.Length, 3), Mood = info?.Mood, Seed = timeline.Count * 7 + 3, End = true, Scene = plan.Scenes.Count - 1,
                Subs = info?.Subs ?? (info is not null && catalog.HasBurnedSubs(info.Source) ? "bottom" : null),
            });
            left -= frames;
        }
    }

    /// <summary>Corre Scripts/edit.py: deja edit.mp4, subs.ass y sfx.wav.</summary>
    private async Task<string> RunEditorAsync(IReadOnlyList<EditShot> timeline, IReadOnlyList<EditPop> pops, IReadOnlyList<(string Word, double Start, double End)> words,
        double seconds, VideoPlan plan, VideoRenderOptions opt, string dir, CancellationToken ct)
    {
        var fonts = Path.Combine(dir, "fonts"); // relativa al video: "C:" rompe el filtro de subtítulos
        Directory.CreateDirectory(fonts);
        foreach (var f in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Resources", "Fonts"), "*.ttf"))
            File.Copy(f, Path.Combine(fonts, Path.GetFileName(f)), overwrite: true);
        var job = Path.Combine(dir, "timeline.json");
        var json = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
        };
        var techno = plan.Tags.Append(plan.Title).Any(t => Regex.IsMatch(t, "cyber|hacker|robot|mecha|android", RegexOptions.IgnoreCase));
        await File.WriteAllTextAsync(job, System.Text.Json.JsonSerializer.Serialize(new
        {
            fps = Fps, dir, @out = "edit.mp4", fonts, accent = techno ? "glitch" : "flash",
            shots = timeline, pops, words = words.Select(w => new object[] { w.Word, Math.Round(w.Start, 3), Math.Round(w.End, 3) }), seconds,
        }, json), ct);
        var parts = opt.MatcherPython.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sw = Stopwatch.StartNew();
        logger.LogInformation("Montaje: {Shots} tomas ({Cuts})", timeline.Count,
            string.Join(", ", timeline.GroupBy(s => s.Cut).OrderByDescending(g => g.Count()).Select(g => $"{g.Key}={g.Count()}")));
        await RunAsync(parts[0], parts.Skip(1).Concat(["-I", Path.Combine(AppContext.BaseDirectory, "Scripts", "edit.py"), job]), dir, ct,
            TimeSpan.FromHours(3));
        logger.LogInformation("Montaje listo en {Min:F0} min", sw.Elapsed.TotalMinutes);
        return Path.Combine(dir, "edit.mp4");
    }

    /// <summary>Párrafos de voz → scene_NN.wav (Scripts/voice_blocks.py). No se repite si ya está hecho.</summary>
    private async Task SplitVoiceBlocksAsync(VideoPlan plan, VideoRenderOptions opt, string dir, CancellationToken ct)
    {
        var scenes = Enumerable.Range(1, plan.Scenes.Count).Select(i => Path.Combine(dir, $"scene_{i.ToString("00", CultureInfo.InvariantCulture)}.wav")).ToList();
        if (File.Exists(Path.Combine(dir, "voice_blocks.json")) && scenes.All(File.Exists)) return;
        var parts = opt.MatcherPython.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var (output, err) = await RunFullAsync(parts[0], parts.Skip(1).Concat(
            ["-I", Path.Combine(AppContext.BaseDirectory, "Scripts", "voice_blocks.py"), dir]), dir, ct, TimeSpan.FromMinutes(40));
        foreach (var line in err.Split('\n', StringSplitOptions.TrimEntries).Where(l => l.StartsWith("voice_", StringComparison.Ordinal)))
            logger.LogInformation("{Line}", line);
        logger.LogInformation("{Out}", output.Trim());
        if (scenes.FirstOrDefault(s => !File.Exists(s)) is { } missing)
            throw new InvalidOperationException($"Los párrafos de voz no traen {Path.GetFileName(missing)}");
    }

    // ── Tomas ancladas a la narración ──────────────────────────────────────

    /// <summary>
    /// Tiempos reales de cada palabra (alineación forzada) → en qué segundo arranca
    /// cada toma del storyboard. Deja shots_plan.txt con cada corte (escena,
    /// segundo, palabras, qué se muestra) para revisar la sincronía sin ver el video.
    /// </summary>
    private async Task<List<VideoShot>> PlanAnchoredAsync(VideoPlan plan, IReadOnlyList<string> voiceParts,
        IReadOnlyList<double> spans, IReadOnlyList<double> gaps, List<(string Word, double Start, double End)> words, List<(PopSpec Pop, int Scene, double At)> pops,
        VideoRenderOptions opt, string dir, CancellationToken ct)
    {
        // Lo que la voz LEYÓ (con el glosario aplicado), no la narración: es lo que suena.
        var spoken = plan.Scenes.Select(s => VideoPlan.ForSpeech(s.Narration, plan.Pronunciations)).ToList();
        var heard = await WordTimesAsync(voiceParts, spoken, opt, dir, ct);
        var anchors = new List<IReadOnlyList<double?>>();
        var report = new StringBuilder();
        var sceneStart = 0.0;
        var missing = 0;
        for (var i = 0; i < plan.Scenes.Count; i++)
        {
            var scene = plan.Scenes[i];
            var seconds = spans[i] - gaps[i];
            var starts = ShotTiming.WordStarts(scene.Narration, heard.GetValueOrDefault(voiceParts[i]) ?? [], seconds);
            var list = new List<double?>();
            var from = 0;
            foreach (var spec in scene.Shots ?? [])
            {
                var found = ShotTiming.FindAnchor(scene.Narration, starts, spec.At, from);
                if (found is { } f) from = f.Word;
                else if (list.Count > 0) missing++;
                list.Add(found?.Time);
                report.Append(CultureInfo.InvariantCulture,
                    $"{i + 1,2} {sceneStart + (found?.Time ?? 0),7:F2}s  «{spec.At}»{(found is null && list.Count > 1 ? " (NO ENCONTRADO)" : "")} → {spec.Show}\n");
            }
            anchors.Add(list);
            foreach (var pop in scene.Pops ?? [])
                if (ShotTiming.FindAnchor(scene.Narration, starts, pop.At) is { } p)
                    pops.Add((pop, i, Math.Max(sceneStart, sceneStart + p.Time - ShotTiming.LeadSeconds)));
            words.AddRange(EditTimeline.DisplayWords(scene.Narration, starts, sceneStart, sceneStart + seconds));
            sceneStart += spans[i];
        }
        await File.WriteAllTextAsync(Path.Combine(dir, "shots_plan.txt"), report.ToString(), ct);
        // Con catálogo hay metraje de sobra: ninguna toma dura más de ~4 s.
        var shots = opt.Catalog is null
            ? ShotTiming.PlanAnchoredShots(spans, anchors, opt.ShotSeconds)
            : ShotTiming.PlanAnchoredShots(spans, anchors, EditFillerSeconds, EditMaxHoldSeconds, EditMinShotSeconds,
                // Una historia respira: se ve lo que se cuenta, sin un corte cada segundo y medio.
                // Con las tomas revisadas a mano, cada una dura hasta la siguiente: sin rellenos en el medio.
                s => plan.ShotsReviewed ? (EditFillerSeconds, double.MaxValue, EditMinShotSeconds) : plan.Topics?.Any(t => t.Story && s + 1 >= t.From && s + 1 <= t.To) == true ? (3.0, 4.6, 1.9) : null);
        logger.LogInformation("Tomas ancladas: {Shots} ({Named} con referencia, {Missing} anclas no encontradas, tiempos {Src})",
            shots.Count, shots.Count(s => s.Slot >= 0), missing, heard.Count > 0 ? "alineados con la voz" : "estimados por letras");
        return shots;
    }

    /// <summary>
    /// Corre Scripts/word_times.py: alineación forzada del texto que leyó la voz
    /// (<paramref name="spoken"/>) contra el audio de cada escena (ya recortado, el
    /// que suena en el video). Si falla, devuelve vacío y los tiempos se estiman por
    /// letras — salvo con <see cref="VideoRenderOptions.RequireWordTimes"/>, que corta el render.
    /// </summary>
    private async Task<Dictionary<string, List<(string Word, double Start)>>> WordTimesAsync(
        IReadOnlyList<string> voiceParts, IReadOnlyList<string> spoken, VideoRenderOptions opt, string dir, CancellationToken ct)
    {
        var result = new Dictionary<string, List<(string, double)>>();
        var job = Path.Combine(dir, "word_times_job.json");
        var output = Path.Combine(dir, "word_times.json");
        await File.WriteAllTextAsync(job, System.Text.Json.JsonSerializer.Serialize(
            new { files = voiceParts, texts = spoken }), ct);
        try
        {
            var parts = opt.MatcherPython.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var script = Path.Combine(AppContext.BaseDirectory, "Scripts", "word_times.py");
            var sw = Stopwatch.StartNew();
            var (_, err) = await RunFullAsync(parts[0], parts.Skip(1).Concat(["-I", script, job, output]), dir, ct, TimeSpan.FromMinutes(30));
            // Por escena: palabras alineadas y confianza (marca las dudosas).
            foreach (var line in err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (line.StartsWith("voice_", StringComparison.Ordinal) || line.StartsWith("word_times:", StringComparison.Ordinal))
                    logger.LogInformation("Alineado {Line}", line);
            using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(output, ct));
            foreach (var file in doc.RootElement.EnumerateObject())
                result[file.Name] = file.Value.EnumerateArray()
                    .Select(w => (w[0].GetString() ?? "", w[1].GetDouble())).ToList();
            logger.LogInformation("Alineación forzada: tiempos de {Words} palabras en {Secs:F0}s",
                result.Values.Sum(v => v.Count), sw.Elapsed.TotalSeconds);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or System.Text.Json.JsonException)
        {
            var msg = ex.Message.Length > 600 ? ex.Message[^600..] : ex.Message;
            if (opt.RequireWordTimes)
                throw new InvalidOperationException($"Sin tiempos por palabra (--require-word-times): {msg}", ex);
            logger.LogWarning("Alineación no disponible ({Msg}) — tiempos estimados por letras", msg);
        }
        return result;
    }

    /// <summary>
    /// Referencia de una toma (póster, logo, tarjeta, personaje, IA, arte) →
    /// cuadro 1920x1080 listo para la toma. Null si no hay imagen: la toma va
    /// con un clip. Los cuadros quedan en caché en mentions/.
    /// </summary>
    private async Task<string?> MentionFrameAsync(ShotReference r, IReadOnlyList<string> keyArt, string dir,
        VideoRenderOptions opt, int[] aiLeft, CancellationToken ct)
    {
        var key = $"{r.Kind}|{r.Value}|{r.Detail}|{r.Image}";
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..12];
        Directory.CreateDirectory(Path.Combine(dir, "mentions"));
        var frame = Path.Combine(dir, "mentions", $"frame_{r.Kind.ToString().ToLowerInvariant()}_{hash}.jpg");
        if (File.Exists(frame)) return frame;
        var background = keyArt.FirstOrDefault();
        try
        {
            switch (r.Kind)
            {
                case ShotKind.Logo:
                    var logos = new List<(string, string?)>();
                    foreach (var name in r.Names) logos.Add((name, await mentions.LogoAsync(name, dir, ct)));
                    if (logos.Count == 0) return null;
                    CardRenderer.RenderLogos(logos, background, frame);
                    return frame;
                case ShotKind.Card:
                    if (r.Value.Length == 0) return null;
                    var image = r.Image is null ? null : await RawMentionImageAsync(ShotReference.Parse(r.Image), keyArt, dir, ct);
                    CardRenderer.RenderCard(r.Value, r.Detail, image, image ?? background, frame);
                    return frame;
                case ShotKind.Character or ShotKind.Photo:
                    var people = new List<(string, string)>();
                    foreach (var name in r.Names)
                        if (await RawMentionImageAsync(r with { Value = name }, keyArt, dir, ct) is { } pic) people.Add((name, pic));
                    if (people.Count == 0) return null;
                    CardRenderer.RenderPortraits(people, background, frame);
                    return frame;
                case ShotKind.Ai:
                    if (aiLeft[0] <= 0 || r.Value.Length == 0) return null;
                    aiLeft[0]--;
                    var raw = await GenerateImageAsync(new VideoScene { ImagePrompt = r.Value },
                        BitConverter.ToUInt16(Convert.FromHexString(hash[..4])), Path.Combine(dir, "mentions"), "ai_" + hash, ct);
                    if (raw is null) return null;
                    await RunAsync(opt.FfmpegPath, FrameArgs(raw, frame, isAiImage: true), dir, ct);
                    return frame;
                case ShotKind.Image:
                    var file = ImagePath(r.Value, dir);
                    if (file is null)
                    {
                        logger.LogWarning("Toma \"image: {Value}\": no existe el archivo", r.Value);
                        return null;
                    }
                    // Las elegidas a mano vienen de Pollinations: se recorta su marca de agua.
                    await RunAsync(opt.FfmpegPath, FrameArgs(file, frame, isAiImage: true), dir, ct);
                    return frame;
                default:
                    var picture = await RawMentionImageAsync(r, keyArt, dir, ct);
                    if (picture is null) return null;
                    await RunAsync(opt.FfmpegPath, FrameArgs(picture, frame, isAiImage: false), dir, ct);
                    return frame;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
        {
            logger.LogWarning("Toma \"{Kind}: {Value}\" falló: {Msg}", r.Kind, r.Value, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Ruta de una toma "image:": absoluta, o relativa a la carpeta del render. Null si
    /// no existe o no es una imagen. Público para tests.
    /// </summary>
    public static string? ImagePath(string value, string dir)
    {
        var v = value.Trim().Trim('"');
        if (v.Length == 0) return null;
        var path = Path.GetFullPath(Path.IsPathRooted(v) ? v : Path.Combine(dir, v));
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".webp" && File.Exists(path) ? path : null;
    }

    /// <summary>Póster, personaje o arte oficial → la imagen tal cual (sin componer).</summary>
    private async Task<string?> RawMentionImageAsync(ShotReference r, IReadOnlyList<string> keyArt, string dir, CancellationToken ct) =>
        r.Kind switch
        {
            ShotKind.Poster => await mentions.PosterAsync(r.Value, dir, ct),
            ShotKind.Character => await mentions.CharacterAsync(r.Value, dir, ct),
            ShotKind.Photo => await mentions.PhotoAsync(r.Value, dir, ct),
            ShotKind.Logo => await mentions.LogoAsync(r.Names.FirstOrDefault() ?? r.Value, dir, ct),
            ShotKind.KeyArt => keyArt.LastOrDefault(), // la portada (vertical) antes que el banner
            _ => null,
        };

    // ── Voz ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Recorta solo el silencio que sobra en los bordes: deja 0,10 s al inicio y
    /// 0,15 s al final, con umbral −55 dB (debajo del aire de la voz, ~−49 dB) y
    /// fundidos de 30/60 ms. Antes cortaba a −45 dB con fundidos de 10 ms y la
    /// escena siguiente arrancaba a mitad de una respiración: click en cada empalme
    /// (prueba de oído D/E del 26-nov-2026). No toca el sonido de la voz. Mono
    /// 24 kHz, la frecuencia nativa de Qwen3. Público para tests.
    /// </summary>
    public static List<string> TrimVoiceArgs(string input, string output) =>
    [
        "-y", "-i", input, "-af",
        "silenceremove=start_periods=1:start_threshold=-55dB:start_silence=0.10," +
        "areverse,silenceremove=start_periods=1:start_threshold=-55dB:start_silence=0.15," +
        "afade=t=in:d=0.06,areverse,afade=t=in:d=0.03",
        "-ar", "24000", "-ac", "1", "-c:a", "pcm_s16le", output,
    ];

    // ── Tomas ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Parte cada escena (voz + pausa) en tomas de ~<paramref name="shotSeconds"/>,
    /// todas del mismo largo dentro de la escena. Las tomas cubren el video sin
    /// huecos ni solapes. Público para tests.
    /// </summary>
    public static List<VideoShot> PlanShots(IReadOnlyList<double> sceneSpans, double shotSeconds)
    {
        var shots = new List<VideoShot>();
        var t = 0.0;
        for (var s = 0; s < sceneSpans.Count; s++)
        {
            var count = Math.Max(1, (int)Math.Round(sceneSpans[s] / shotSeconds));
            var d = sceneSpans[s] / count;
            for (var j = 0; j < count; j++)
                shots.Add(new VideoShot(s, j, t + j * d, d));
            t += sceneSpans[s];
        }
        return shots;
    }

    /// <summary>
    /// Qué se ve en cada toma. La primera de cada escena es siempre su imagen
    /// (la que eligió el storyboard); las demás rotan clip del tráiler →
    /// fotograma del tráiler → imagen de la escena, lo que da ~1/3 de clips como
    /// la referencia. Sin tráiler, todo sale de las imágenes. Público para tests.
    /// </summary>
    public static ShotSource ChooseShotSource(VideoShot shot, int index, int clips, int stills)
    {
        if (shot.Slot == 0) return ShotSource.SceneImage;
        return (shot.Slot % 3) switch
        {
            1 when clips > 0 => ShotSource.TrailerClip,
            2 when stills > 0 => ShotSource.TrailerStill,
            0 when clips > 0 => ShotSource.TrailerClip,
            _ => stills > 0 && index % 2 == 0 ? ShotSource.TrailerStill : ShotSource.SceneImage,
        };
    }

    /// <summary>
    /// Elige el próximo elemento de una lista rotativa (tramos o fotogramas del
    /// tráiler, por su segundo en el tráiler) que esté a más de
    /// <paramref name="minDistance"/> s del último usado. Si ninguno cumple, el
    /// siguiente en la rotación. -1 si la lista está vacía. Público para tests.
    /// </summary>
    public static int PickAwayFrom(IReadOnlyList<double> times, ref int turn, double? last, double minDistance = 8,
        ISet<double>? used = null)
    {
        if (times.Count == 0) return -1;
        // 1º: un momento sin usar y lejos del último; 2º: lejos aunque repita; 3º: el que sigue.
        foreach (var requireUnused in new[] { true, false })
        {
            for (var step = 0; step < times.Count; step++)
            {
                var i = (turn + step) % times.Count;
                if (requireUnused && used?.Contains(times[i]) == true) continue;
                if (last is not null && Math.Abs(times[i] - last.Value) <= minDistance) continue;
                turn = i + 1;
                used?.Add(times[i]);
                return i;
            }
            if (used is null) break;
        }
        var fallback = turn % times.Count;
        turn = fallback + 1;
        return fallback;
    }

    /// <summary>
    /// Imagen fija → toma con movimiento (Ken Burns). Seis movimientos distintos
    /// (acercar, alejar, paneos y acercamientos a un costado) para que la misma
    /// imagen en dos tomas parezca otra. Se escala a 4K antes del zoompan para
    /// que no tiemble. Sin audio: la voz va aparte. Público para tests.
    /// </summary>
    public static List<string> ImageShotArgs(string image, int frames, int variant, bool flash, string output,
        bool gentle = false)
    {
        var d = frames.ToString(CultureInfo.InvariantCulture);
        // Tarjetas, logos y pósters: un acercamiento leve y centrado, así el texto
        // y los bordes no se salen del cuadro.
        var (z, x, y) = gentle ? ($"1+0.04*on/{d}", "iw/2-(iw/zoom/2)", "ih/2-(ih/zoom/2)") : (variant % 6) switch
        {
            0 => ($"1+0.12*on/{d}", "iw/2-(iw/zoom/2)", "ih/2-(ih/zoom/2)"),
            1 => ($"1.15-0.12*on/{d}", "iw/2-(iw/zoom/2)", "ih/2-(ih/zoom/2)"),
            2 => ("1.12", $"(iw-iw/zoom)*on/{d}", "ih/2-(ih/zoom/2)"),
            3 => ("1.12", $"(iw-iw/zoom)*(1-on/{d})", "ih/2-(ih/zoom/2)"),
            4 => ($"1.2+0.1*on/{d}", "iw*0.08", "ih*0.08"),
            _ => ($"1.2+0.1*on/{d}", "iw-iw/zoom-iw*0.08", "ih/2-(ih/zoom/2)"),
        };
        var filter = $"scale=3840:2160:force_original_aspect_ratio=increase,crop=3840:2160," +
                     $"zoompan=z='{z}':x='{x}':y='{y}':d={d}:s=1920x1080:fps={Fps},format=yuv420p" +
                     (flash ? ",fade=t=in:st=0:d=0.1:color=white" : "");
        return
        [
            "-y", "-i", image, "-vf", filter, "-frames:v", d, "-an",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-r", Fps.ToString(CultureInfo.InvariantCulture), output,
        ];
    }

    /// <summary>
    /// Toma de la pantalla final: imagen quieta (sin zoompan, así nada se mueve
    /// debajo de los elementos), desenfocada, oscurecida y con fundido desde negro.
    /// Público para tests.
    /// </summary>
    public static List<string> EndScreenArgs(string image, int frames, string output)
    {
        var d = frames.ToString(CultureInfo.InvariantCulture);
        return
        [
            "-y", "-loop", "1", "-i", image,
            "-vf", "scale=1920:1080:force_original_aspect_ratio=increase,crop=1920:1080," +
                   $"gblur=sigma=12,eq=brightness=-0.18,fps={Fps},fade=t=in:st=0:d=0.6,format=yuv420p",
            "-frames:v", d, "-an",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-r", Fps.ToString(CultureInfo.InvariantCulture), output,
        ];
    }

    /// <summary>
    /// Tramo del tráiler → toma de video (sin su audio). Llena el cuadro 16:9.
    /// Público para tests.
    /// </summary>
    public static List<string> ClipShotArgs(string trailer, double start, int frames, bool flash, string output,
        double slowdown = 1)
    {
        var d = frames.ToString(CultureInfo.InvariantCulture);
        var slow = slowdown > 1.001 ? $"setpts={slowdown.ToString("0.###", CultureInfo.InvariantCulture)}*PTS," : "";
        var filter = $"{slow}scale=1920:1080:force_original_aspect_ratio=increase,crop=1920:1080,fps={Fps},format=yuv420p" +
                     (flash ? ",fade=t=in:st=0:d=0.1:color=white" : "");
        return
        [
            "-y", "-ss", start.ToString("0.###", CultureInfo.InvariantCulture), "-i", trailer,
            "-vf", filter, "-frames:v", d, "-an",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-r", Fps.ToString(CultureInfo.InvariantCulture), output,
        ];
    }

    /// <summary>
    /// Fuentes de metraje del video: las del plan (<see cref="VideoPlan.Footage"/>)
    /// o, en planes sin manifiesto, el tráiler de AniList / --clip como "trailer".
    /// </summary>
    private static List<FootageSource> FootageSources(VideoPlan plan, FootageLibrary? footage = null) =>
        plan.Footage is { Count: > 0 }
            ? plan.Footage
            : (footage?.Pools ?? []).Select(p => new FootageSource { Id = p.Id, Kind = p.Kind }).ToList();

    /// <summary>
    /// Baja (si hace falta) y corta cada fuente de metraje. Un plano que aparece en
    /// dos fuentes (el teaser y el tráiler repiten planos) queda como el mismo
    /// momento: usado en una, usado en las dos. Una fuente que falla se saltea.
    /// </summary>
    private async Task<FootageLibrary> PrepareFootageAsync(VideoPlan plan, VideoResearch? research,
        VideoRenderOptions opt, string dir, CancellationToken ct)
    {
        var pools = new List<FootagePool>();
        var kept = new List<(float[] Signature, int Moment, string Pool)>();
        if (opt.Catalog is { } catalog)
        {
            // Con catálogo, el metraje ya está bajado y cortado: sus planos usables,
            // con el mismo id que eligió el director.
            foreach (var source in catalog.Sources)
            {
                var path = catalog.PathOf(source.File);
                if (!File.Exists(path)) { logger.LogWarning("Catálogo: falta el video {Path}", path); continue; }
                var segments = catalog.Usable.Where(s => s.Source == source.Id)
                    .Select(s => new FootageSegment(s.Start, s.Length, catalog.PathOf(s.Still), s.Start + s.Length / 2, s.Moment, s.Id))
                    .ToList();
                if (segments.Count > 0) pools.Add(new FootagePool(source.Id, source.Kind, path, segments));
            }
            logger.LogInformation("Metraje del catálogo {Series}: {Pools} videos, {Shots} planos",
                catalog.Series, pools.Count, pools.Sum(p => p.Segments.Count));
            return new FootageLibrary(pools);
        }
        if (plan.Footage is { Count: > 0 })
        {
            Directory.CreateDirectory(Path.Combine(dir, "footage"));
            foreach (var source in plan.Footage)
            {
                // El id es nombre de archivo y la url va a yt-dlp: se validan para que
                // un plan mal escrito no escriba fuera de footage/ ni pase opciones.
                if (!FootageSource.IsValidId(source.Id) || source.Url is { Length: > 0 } u && !FootageSource.IsValidUrl(u))
                {
                    logger.LogWarning("Metraje \"{Id}\" ignorado: id [a-z0-9-] y url https:// obligatorios", source.Id);
                    continue;
                }
                var file = source.File is { Length: > 0 } ? Path.GetFullPath(Path.Combine(dir, source.File)) : null;
                if (file is not null && !file.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning("Metraje \"{Id}\": file fuera de la carpeta del video — se ignora", source.Id);
                    file = null;
                }
                if (await PreparePoolAsync(source.Id, source.Kind, source.Url, file,
                        Path.Combine(dir, "footage"), source.Id, kept, opt, ct) is { } pool)
                    pools.Add(pool);
            }
        }
        else if (!string.IsNullOrWhiteSpace(research?.TrailerUrl)
                 && await PreparePoolAsync("trailer", "trailer", research.TrailerUrl, null, dir, "trailer", kept, opt, ct) is { } pool)
            pools.Add(pool);
        return new FootageLibrary(pools);
    }

    /// <summary>
    /// Baja un video oficial (YouTube, vía yt-dlp) y lo corta por cambios de
    /// plano: los tramos de <see cref="MinSegmentSeconds"/> o más son planos posibles y de cada uno sale un
    /// fotograma. En tráileres y teasers se descartan el principio y el final
    /// (logos, fechas, créditos); en videoclips, solo los bordes. Si algo falla,
    /// null: el video sale con las otras fuentes, o solo con imágenes.
    /// </summary>
    private async Task<FootagePool?> PreparePoolAsync(string id, string kind, string? url, string? file, string folder,
        string name, List<(float[] Signature, int Moment, string Pool)> kept, VideoRenderOptions opt, CancellationToken ct)
    {
        try
        {
            var path = file is not null && File.Exists(file) ? file
                : Directory.GetFiles(folder, $"{name}.*").FirstOrDefault(f =>
                    !f.EndsWith(".part", StringComparison.Ordinal) && !f.EndsWith(".jpg", StringComparison.Ordinal));
            if (path is null)
            {
                if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("sin archivo ni url");
                var parts = opt.YtDlpCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var ytArgs = parts.Skip(1).Concat(
                [
                    "-q", "--no-warnings", "--no-playlist",
                    "-f", "bv*[ext=mp4][height<=1080]/bv*[height<=1080]/best[height<=1080]",
                    "-o", $"{name}.%(ext)s",
                ]).ToList();
                // En GitHub Actions: proxy WARP y cookies (los pone el workflow,
                // igual que en news-cron) y node como respaldo de deno para el
                // "n challenge" de YouTube.
                if (Environment.GetEnvironmentVariable("YTDLP_PROXY") is { Length: > 0 } proxy)
                    ytArgs.AddRange(["--proxy", proxy]);
                if (Environment.GetEnvironmentVariable("YTDLP_COOKIES") is { Length: > 0 } cookies && File.Exists(cookies))
                    ytArgs.AddRange(["--cookies", cookies]);
                if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
                    ytArgs.AddRange(["--js-runtimes", "node"]);
                ytArgs.AddRange(["--", url]); // "--": la url nunca se lee como opción
                await RunAsync(parts[0], ytArgs, folder, ct, TimeSpan.FromMinutes(5));
                path = Directory.GetFiles(folder, $"{name}.*").First(f =>
                    !f.EndsWith(".part", StringComparison.Ordinal) && !f.EndsWith(".jpg", StringComparison.Ordinal));
            }

            var duration = await ProbeDurationAsync(opt, path, ct);
            var (_, err) = await RunFullAsync(opt.FfmpegPath,
                ["-hide_banner", "-i", path, "-vf", "scale=320:-2,select='gt(scene,0.3)',showinfo", "-an", "-f", "null", "-"],
                folder, ct, TimeSpan.FromMinutes(5));
            var cuts = new List<double> { 0 };
            cuts.AddRange(ShowInfoTime().Matches(err).Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)));
            cuts.Add(duration);

            // Los créditos del staff (texto en japonés encima de la imagen) se
            // concentran al principio y al final de un tráiler: visto en el de
            // Frieren. Un videoclip cuenta su historia de punta a punta.
            var musicVideo = kind is "mv" or "opening" or "ending";
            var (head, tail) = musicVideo ? (3.0, 6.0) : (Math.Max(2, duration * 0.15), Math.Max(6, duration * 0.10));
            var pool = new FootagePool(id, kind, path, []);
            var own = new List<float[]>();
            for (var i = 0; i + 1 < cuts.Count && pool.Segments.Count < 80; i++)
            {
                var (a, b) = (cuts[i] + 0.15, cuts[i + 1] - 0.15);
                if (a < head || b > duration - tail || b - a < MinSegmentSeconds) continue;

                var still = Path.Combine(folder, $"{name}_seg_{i:000}.jpg");
                if (!File.Exists(still))
                    await RunAsync(opt.FfmpegPath,
                        ["-y", "-ss", ((a + b) / 2).ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
                         "-frames:v", "1", "-q:v", "2", still], folder, ct);

                // Un tráiler vuelve varias veces al mismo lugar: si este plano se
                // parece a uno ya elegido de la misma fuente, se descarta (si no, salen
                // dos tomas iguales). Si se parece a uno de OTRA fuente, comparte su momento.
                var signature = ImageSignature(still);
                if (signature is null || own.Any(k => SignatureDistance(k, signature) < SimilarSignature)) continue;
                own.Add(signature);
                var twin = kept.FirstOrDefault(k => k.Pool != id && SignatureDistance(k.Signature, signature) < SimilarSignature);
                var moment = twin.Signature is not null ? twin.Moment : kept.Count;
                kept.Add((signature, moment, id));
                pool.Segments.Add(new FootageSegment(a, b - a, still, (a + b) / 2, moment));
            }
            logger.LogInformation("Metraje {Id} ({Kind}): {Secs:F0}s, {Segments} planos usables",
                id, kind, duration, pool.Segments.Count);
            return pool.Segments.Count == 0 ? null : pool;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning("Sin metraje {Id} ({Url}): {Msg}",
                id, url, ex.Message.Length > 300 ? ex.Message[..300] : ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Arranque de director.md: de qué fuente sale cada escena y por qué, y qué
    /// menciones pasaron a metraje porque ya se habían presentado. El loop de
    /// tomas agrega después una línea por toma.
    /// </summary>
    private static StringBuilder DirectorReport(VideoPlan plan, IReadOnlyList<FootageRoute> routes, IntroductionResult intro)
    {
        var sb = new StringBuilder("# Dirección\n\n## Fuente de cada escena\n\n");
        for (var i = 0; i < plan.Scenes.Count; i++)
        {
            var text = plan.Scenes[i].Narration;
            sb.Append(CultureInfo.InvariantCulture,
                $"- {i + 1}: **{string.Join(" + ", routes[i].Ids)}** ({routes[i].Reason}) — {(text.Length > 70 ? text[..70] + "…" : text)}\n");
        }
        sb.Append("\n## Presentaciones repetidas\n\n");
        foreach (var c in intro.Changes)
            sb.Append(CultureInfo.InvariantCulture,
                $"- esc {c.Scene} «{c.At}»: `{c.Original}` → {(c.Now is null ? "metraje" : $"`{c.Now}`")} ({c.Reason})\n");
        if (intro.Changes.Count == 0) sb.Append("- ninguna\n");
        sb.Append("\n## Tomas\n\n```\n");
        return sb;
    }

    /// <summary>
    /// Plano más corto que se guarda. Los tráileres nuevos cortan muy rápido (el de
    /// Edgerunners 2: 8 de 140 planos pasan de 1,2 s): un plano corto sirve como
    /// fotograma, y como clip solo si cubre el 60% de la toma.
    /// </summary>
    public const double MinSegmentSeconds = 0.6;

    [GeneratedRegex(@"pts_time:([\d.]+)")]
    internal static partial Regex ShowInfoTime();

    /// <summary>Diferencia media (0–255) por debajo de la cual dos planos se consideran el mismo.</summary>
    public const float SimilarSignature = 22f;

    /// <summary>
    /// Huella de una imagen: 32×18 en escala de grises. Dos fotogramas del mismo
    /// lugar dan huellas cercanas aunque cambie un detalle. Público para tests.
    /// </summary>
    public static float[]? ImageSignature(string path)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(path);
        if (bitmap is null) return null;
        using var small = bitmap.Resize(new SkiaSharp.SKImageInfo(32, 18), new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear));
        if (small is null) return null;
        var sig = new float[32 * 18];
        for (var y = 0; y < 18; y++)
            for (var x = 0; x < 32; x++)
            {
                var c = small.GetPixel(x, y);
                sig[y * 32 + x] = 0.299f * c.Red + 0.587f * c.Green + 0.114f * c.Blue;
            }
        return sig;
    }

    /// <summary>Diferencia media absoluta entre dos huellas (0 = iguales). Público para tests.</summary>
    public static float SignatureDistance(float[] a, float[] b)
    {
        var sum = 0f;
        for (var i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return sum / a.Length;
    }

    // ── Imágenes ────────────────────────────────────────────────────────────

    private async Task<List<string>> DownloadKeyArtAsync(VideoResearch? research, string dir, CancellationToken ct)
    {
        var files = new List<string>();
        if (research is null) return files;
        foreach (var (url, name) in new[] { (research.BannerImageUrl, "keyart_banner"), (research.CoverImageUrl, "keyart_cover") })
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            var path = Path.Combine(dir, name + ".jpg");
            try
            {
                if (!File.Exists(path))
                    await File.WriteAllBytesAsync(path,
                        await httpFactory.CreateClient("youtube-research").GetByteArrayAsync(url, ct), ct);
                files.Add(path);
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "No se pudo bajar el arte oficial {Url}", url);
            }
        }
        return files;
    }

    /// <summary>
    /// Pollinations: generación gratis y sin key, con dos condiciones verificadas
    /// el 24-nov-2026: UNA imagen cada 45 s por IP (si no, 402 FREE_LIMIT con
    /// "Retry after Ns") y una marca de agua abajo a la derecha que se recorta en
    /// <see cref="FrameArgs"/>. Por eso va secuencial, con pausa entre pedidos,
    /// y ante un 402 espera lo que dice el mensaje.
    /// </summary>
    private async Task<string?> GenerateImageAsync(VideoScene scene, int index, string dir, string n, CancellationToken ct)
    {
        var path = Path.Combine(dir, $"raw_{n}.jpg");
        if (File.Exists(path)) return path;
        if (string.IsNullOrWhiteSpace(scene.ImagePrompt)) return null;

        var prompt = $"{scene.ImagePrompt}, anime illustration style, cinematic lighting, highly detailed, no text";
        var url = $"https://image.pollinations.ai/prompt/{Uri.EscapeDataString(prompt)}" +
                  $"?width=1280&height=720&seed={1000 + index}";
        var http = httpFactory.CreateClient("pollinations");
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            var wait = _nextPollinationsAt - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            _nextPollinationsAt = DateTime.UtcNow + PollinationsInterval;
            try
            {
                using var resp = await http.GetAsync(url, ct);
                var type = resp.Content.Headers.ContentType?.MediaType ?? "";
                if (resp.IsSuccessStatusCode && type.StartsWith("image/", StringComparison.Ordinal))
                {
                    await File.WriteAllBytesAsync(path, await resp.Content.ReadAsByteArrayAsync(ct), ct);
                    logger.LogInformation("Imagen IA escena {N} lista", n);
                    return path;
                }

                var body = await resp.Content.ReadAsStringAsync(ct);
                var retry = RetryAfter().Match(body);
                if (retry.Success)
                    _nextPollinationsAt = DateTime.UtcNow + TimeSpan.FromSeconds(int.Parse(retry.Groups[1].Value) + 2);
                logger.LogWarning("Pollinations {Code} (escena {N}, intento {Attempt}): {Body}",
                    (int)resp.StatusCode, n, attempt, body.Length > 200 ? body[..200] : body);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("Pollinations falló (escena {N}, intento {Attempt}): {Msg}", n, attempt, ex.Message);
            }
        }
        return null;
    }

    private static readonly TimeSpan PollinationsInterval = TimeSpan.FromSeconds(47);
    private DateTime _nextPollinationsAt = DateTime.MinValue;

    [GeneratedRegex(@"Retry after (\d+)\s*s", RegexOptions.IgnoreCase)]
    private static partial Regex RetryAfter();

    /// <summary>
    /// Cualquier imagen → cuadro 1920x1080. Fondo: la misma imagen llenando el
    /// cuadro, desenfocada y oscurecida; encima, la imagen entera sin recortar.
    /// Una imagen 16:9 se tapa a sí misma; una portada vertical o un banner muy
    /// ancho quedan centrados sin deformarse. A las imágenes de IA se les corta
    /// el 7% de abajo (la marca de agua). Sin imagen: fondo liso de la marca.
    /// </summary>
    public static List<string> FrameArgs(string? image, string output, bool isAiImage)
    {
        if (image is null)
            return ["-y", "-f", "lavfi", "-i", "color=c=0x0b0b14:s=1920x1080", "-frames:v", "1", output];

        var crop = isAiImage ? "crop=iw:ih*0.93:0:0," : "";
        var filter =
            $"[0:v]{crop}split[a][b];" +
            "[a]scale=1920:1080:force_original_aspect_ratio=increase,crop=1920:1080,boxblur=28:4,eq=brightness=-0.18[bg];" +
            "[b]scale=1920:1080:force_original_aspect_ratio=decrease[fg];" +
            "[bg][fg]overlay=(W-w)/2:(H-h)/2,format=yuvj420p";
        return ["-y", "-i", image, "-filter_complex", filter, "-frames:v", "1", "-q:v", "2", output];
    }

    // ── Subtítulos ──────────────────────────────────────────────────────────

    /// <summary>
    /// Junta los SRT de cada escena en uno solo, corriendo cada uno por el
    /// inicio de su escena y renumerando los cues. Público para tests.
    /// </summary>
    public static string MergeSrt(IEnumerable<(string Srt, TimeSpan Offset)> parts)
    {
        var sb = new StringBuilder();
        var index = 1;
        foreach (var (srt, offset) in parts)
        {
            foreach (Match cue in SrtCue().Matches(srt.Replace("\r\n", "\n")))
            {
                var start = ParseSrtTime(cue.Groups["start"].Value) + offset;
                var end = ParseSrtTime(cue.Groups["end"].Value) + offset;
                sb.Append(index++).Append('\n')
                  .Append(FormatSrtTime(start)).Append(" --> ").Append(FormatSrtTime(end)).Append('\n')
                  .Append(cue.Groups["text"].Value.Trim()).Append("\n\n");
            }
        }
        return sb.ToString();
    }

    private static TimeSpan ParseSrtTime(string s) =>
        TimeSpan.ParseExact(s.Replace('.', ','), @"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture);

    private static string FormatSrtTime(TimeSpan t) =>
        $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";

    [GeneratedRegex(@"^\d+\n(?<start>\d\d:\d\d:\d\d[,.]\d{3}) --> (?<end>\d\d:\d\d:\d\d[,.]\d{3})\n(?<text>.*?)(?:\n\n|\n*\z)",
        RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex SrtCue();

    private static string Metadata(VideoPlan plan, TimeSpan duration, IReadOnlyList<string> musicCredits) => new StringBuilder()
        .AppendLine($"TÍTULO: {plan.Title}")
        .AppendLine($"DURACIÓN: {duration:mm\\:ss}")
        .AppendLine().AppendLine("DESCRIPCIÓN:").AppendLine(plan.Description)
        .AppendLine().AppendLine("Fuentes:").AppendLine(string.Join("\n", plan.Sources.Select(s => "- " + s)))
        // CC BY exige el crédito: va en la descripción del video.
        .Append(musicCredits.Count == 0 ? "" : "\n" + string.Join("\n", musicCredits) + "\n")
        .AppendLine().AppendLine($"TAGS: {string.Join(", ", plan.Tags)}")
        .ToString();

    // ── Procesos ────────────────────────────────────────────────────────────

    /// <summary>
    /// Corre el backend de la voz clonada con un job de todas las escenas:
    ///   "kaggle" → Scripts/kaggle_tts.py (GPU T4 gratis, 30 h/semana; producción),
    ///   "space"  → Scripts/qwen_tts.py (Space de Hugging Face; da para pruebas cortas).
    /// Exit 3 = sin cuota de GPU, 4 = sin credenciales. Lo ya generado queda en
    /// caché y la próxima corrida sigue desde ahí.
    /// </summary>
    private async Task RunQwenTtsAsync(VideoPlan plan, VideoRenderOptions opt, string dir, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(opt.CloneRefText))
            throw new InvalidOperationException("La voz clonada necesita la transcripción exacta de la referencia (--voice-ref-text)");

        var job = new
        {
            space = "Qwen/Qwen3-TTS",
            model = opt.QwenModel,
            @ref = Path.GetFullPath(opt.CloneRef!),
            refText = opt.CloneRefText,
            items = plan.Scenes.Select((s, i) => new
            {
                text = VideoPlan.ForSpeech(s.Narration, plan.Pronunciations),
                @out = Path.Combine(dir, $"scene_{(i + 1).ToString("00", CultureInfo.InvariantCulture)}.wav"),
            }),
        };

        // En GitHub Actions las voces las generan runners en paralelo
        // (youtube/tts_shard.py) y llegan ya hechas: no hay nada que llamar.
        if (job.items.All(it => File.Exists(it.@out)))
        {
            logger.LogInformation("Voz clonada: las {N} escenas ya están generadas", plan.Scenes.Count);
            return;
        }

        var jobPath = Path.Combine(dir, "qwen_job.json");
        await File.WriteAllTextAsync(jobPath, System.Text.Json.JsonSerializer.Serialize(job, VideoPlan.Json), ct);

        var kaggle = opt.QwenBackend.Equals("kaggle", StringComparison.OrdinalIgnoreCase);
        var script = Path.Combine(AppContext.BaseDirectory, "Scripts", kaggle ? "kaggle_tts.py" : "qwen_tts.py");
        var parts = opt.PythonCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var where = kaggle ? "Kaggle" : "Hugging Face";
        var sw = Stopwatch.StartNew();
        logger.LogInformation("Voz clonada: generando en {Where}…", where);
        try
        {
            // Kaggle encola, instala y baja el modelo: puede tardar bastante más que el render.
            var output = await RunAsync(parts[0], parts.Skip(1).Concat(["-I", script, jobPath]), dir, ct,
                TimeSpan.FromMinutes(kaggle ? 60 : 20));
            logger.LogInformation("Voz clonada lista en {Secs:F0}s: {Output}", sw.Elapsed.TotalSeconds, output.Trim());
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("exit 3", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Se acabó la cuota de GPU de {where}. Las escenas ya generadas quedaron guardadas: " +
                "volvé a correr el mismo comando más tarde y sigue desde ahí.", ex);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("exit 4", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Faltan las credenciales de Kaggle: cargá KAGGLE_API_TOKEN (kaggle.com → Settings → API → Generate New Token).", ex);
        }
    }

    /// <summary>
    /// Subtítulos aproximados para una voz sin tiempos: corta la narración en
    /// frases (y las frases largas en las comas) y reparte la duración según la
    /// cantidad de letras de cada pedazo. Público para tests.
    /// </summary>
    public static string EstimateSrt(string narration, double seconds)
    {
        var chunks = new List<string>();
        foreach (var sentence in SentenceSplit().Split(narration.Trim()).Where(s => s.Length > 0))
        {
            if (sentence.Length <= 90) { chunks.Add(sentence); continue; }
            var current = "";
            foreach (var piece in sentence.Split(", "))
            {
                var candidate = current.Length == 0 ? piece : current + ", " + piece;
                if (candidate.Length > 90 && current.Length > 0)
                {
                    chunks.Add(current + ",");
                    current = piece;
                }
                else current = candidate;
            }
            if (current.Length > 0) chunks.Add(current);
        }

        var total = chunks.Sum(c => c.Length);
        var sb = new StringBuilder();
        var t = 0.0;
        for (var i = 0; i < chunks.Count; i++)
        {
            var span = seconds * chunks[i].Length / total;
            sb.Append(i + 1).Append('\n')
              .Append(FormatSrtTime(TimeSpan.FromSeconds(t))).Append(" --> ")
              .Append(FormatSrtTime(TimeSpan.FromSeconds(t + span))).Append('\n')
              .Append(chunks[i]).Append("\n\n");
            t += span;
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"(?<=[.!?…])\s+")]
    private static partial Regex SentenceSplit();

    private Task RunTtsAsync(VideoRenderOptions opt, string text, string audio, string srt, CancellationToken ct)
    {
        // "edge-tts" en el runner; localmente puede ser "python -m edge_tts".
        var parts = opt.TtsCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var args = parts.Skip(1).Concat(
        [
            "--voice", opt.Voice, $"--rate={opt.Rate}", "--text", text,
            "--write-media", audio, "--write-subtitles", srt,
        ]).ToList();
        return RunAsync(parts[0], args, Path.GetDirectoryName(audio)!, ct);
    }

    private async Task<double> ProbeDurationAsync(VideoRenderOptions opt, string file, CancellationToken ct)
    {
        var output = await RunAsync(opt.FfprobePath,
            ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", file],
            Path.GetDirectoryName(file)!, ct);
        return double.Parse(output.Trim(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Corre un proceso con ArgumentList (sin armar una línea de comando a mano:
    /// la narración trae comillas y acentos). Devuelve stdout; si falla, lanza
    /// con el final de stderr.
    /// </summary>
    private static async Task<string> RunAsync(string file, IEnumerable<string> args, string workDir, CancellationToken ct, TimeSpan? limit = null)
        => (await RunFullAsync(file, args, workDir, ct, limit)).Out;

    /// <summary>Igual que <see cref="RunAsync"/> pero también devuelve stderr (donde ffmpeg escribe showinfo).</summary>
    internal static async Task<(string Out, string Err)> RunFullAsync(string file, IEnumerable<string> args, string workDir, CancellationToken ct, TimeSpan? limit = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"No arrancó {file}");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit ?? TimeSpan.FromMinutes(10));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            // Si lo cortó el tope de la corrida (--timeout), no fue este proceso el que tardó de más.
            throw new InvalidOperationException(ct.IsCancellationRequested
                ? $"{file} cortado: se agotó el tope de la corrida (--timeout)"
                : $"{file} no terminó en {(limit ?? TimeSpan.FromMinutes(10)).TotalMinutes:F0} minutos");
        }

        if (process.ExitCode != 0)
        {
            var tail = await stderr;
            if (tail.Length > 1500) tail = tail[^1500..];
            throw new InvalidOperationException($"{file} falló (exit {process.ExitCode}): {tail}");
        }
        return (await stdout, await stderr);
    }
}
