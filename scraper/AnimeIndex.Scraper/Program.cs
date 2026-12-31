using AnimeIndex.Api.Data;
using AnimeIndex.Api.Infrastructure.Cache;
using AnimeIndex.Api.Infrastructure.Scraping;
using AnimeIndex.Scraper.Infrastructure;
using AnimeIndex.Scraper.Infrastructure.Importers;
using AnimeIndex.Scraper.Infrastructure.Discord;
using AnimeIndex.Scraper.Infrastructure.Instagram;
using AnimeIndex.Scraper.Infrastructure.Telegram;
using AnimeIndex.Scraper.Jobs;
using AnimeIndex.Scraper.Strategies;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Formatting.Json;

// ── Catálogo de planos de una serie para los videos de YouTube (LOCAL) ────────
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --youtube-catalog "Cyberpunk: Edgerunners"
//          [--manifest youtube/catalog/<slug>.json] [--catalog-dir youtube-output/catalog/<slug>]
//          [--video s1-trailer:ax5YUmkWf_Y:trailer:1]… [--character "Weak Kingsley"]…
//          [--max-calls 40] [--model gemini-2.5-flash] [--yt-dlp yt-dlp]
// Sin manifiesto ni --video: propone uno (canales verificados) SIN aprobar y termina:
// revisarlo y poner "approved": true. Con --video, el manifiesto queda aprobado.
// Después baja los videos, los corta en planos y los describe con Gemini Vision
// (una llamada por hoja de 6; necesita Ai__ApiKey; --redescribe las pide de nuevo). Corre en local porque YouTube
// bloquea yt-dlp en los runners. Videos, fotogramas y catalog.json van a
// --catalog-dir, FUERA del repo (es público). Se puede volver a correr: retoma.
if (args.Contains("--youtube-catalog"))
{
    Log.Logger = new LoggerConfiguration()
        .MinimumLevel.Override("System.Net.Http", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
        .WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss} {Level:u3} {Message:lj}{NewLine}{Exception}")
        .CreateLogger();
    static string? CatArg(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }
    static List<string> CatArgs(string[] a, string name) =>
        a.Select((v, i) => (v, i)).Where(x => x.v == name && x.i + 1 < a.Length).Select(x => a[x.i + 1]).ToList();
    try
    {
        var series = CatArg(args, "--youtube-catalog") ?? throw new ArgumentException("--youtube-catalog \"<serie>\"");
        var slug = AnimeIndex.Scraper.Infrastructure.YouTube.SeriesCatalog.Slug(series);
        // Los valores por defecto van contra la raíz del repo: `dotnet run --project` puede
        // correr desde la carpeta del proyecto y el manifiesto quedaría fuera de youtube/catalog.
        var repoRoot = Directory.GetCurrentDirectory();
        for (var d = new DirectoryInfo(repoRoot); d is not null; d = d.Parent)
            if (Path.Exists(Path.Combine(d.FullName, ".git"))) { repoRoot = d.FullName; break; }
        var manifestPath = Path.GetFullPath(CatArg(args, "--manifest") ?? Path.Combine(repoRoot, "youtube", "catalog", slug + ".json"));
        var catalogDir = Path.GetFullPath(CatArg(args, "--catalog-dir") ?? Path.Combine(repoRoot, "youtube-output", "catalog", slug));

        var catBuilder = Host.CreateApplicationBuilder(args);
        catBuilder.Services.AddSerilog(Log.Logger);
        var catAi = new AnimeIndex.Scraper.Infrastructure.AiRewrite.AiSettings();
        catBuilder.Configuration.GetSection("Ai").Bind(catAi);
        catAi.Model = CatArg(args, "--model") ?? "gemini-2.5-flash";
        catBuilder.Services.AddSingleton(catAi);
        catBuilder.Services.AddHttpClient("gemini", c => c.Timeout = TimeSpan.FromMinutes(3));
        catBuilder.Services.AddHttpClient("youtube-research", c =>
        {
            c.Timeout = TimeSpan.FromSeconds(30);
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SheicobAnimeBot/1.0 (video research)");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        });
        catBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.AiRewrite.GeminiClient>();
        catBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.YouTube.MentionImageService>();
        catBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.YouTube.SeriesCatalogService>();
        await using var catScope = catBuilder.Build().Services.CreateAsyncScope();
        var builder = catScope.ServiceProvider.GetRequiredService<AnimeIndex.Scraper.Infrastructure.YouTube.SeriesCatalogService>();
        using var catCts = new CancellationTokenSource(TimeSpan.FromMinutes(120));
        var catOpt = new AnimeIndex.Scraper.Infrastructure.YouTube.CatalogOptions(
            YtDlpCommand: CatArg(args, "--yt-dlp") ?? "yt-dlp",
            MaxCalls: int.TryParse(CatArg(args, "--max-calls"), out var mc) ? Math.Clamp(mc, 0, 400) : 40,
            CallSpacingSeconds: double.TryParse(CatArg(args, "--call-spacing"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var gap) ? Math.Clamp(gap, 0, 60) : 7,
            Redescribe: args.Contains("--redescribe"));

        var manifest = File.Exists(manifestPath)
            ? AnimeIndex.Scraper.Infrastructure.YouTube.CatalogManifest.Parse(await File.ReadAllTextAsync(manifestPath))
            : new AnimeIndex.Scraper.Infrastructure.YouTube.CatalogManifest { Series = series };
        // --video id:youtubeId:kind[:temporada] — lo elige una persona: queda aprobado.
        foreach (var v in CatArgs(args, "--video"))
        {
            var p = v.Split(':');
            if (p.Length < 3) throw new ArgumentException($"--video {v}: id:youtubeId:kind[:temporada]");
            manifest.Videos.RemoveAll(x => x.Id == p[0]);
            manifest.Videos.Add(new AnimeIndex.Scraper.Infrastructure.YouTube.CatalogVideo
            {
                Id = p[0], YouTube = p[1], Kind = p[2],
                Season = p.Length > 3 && int.TryParse(p[3], out var season) ? season : null,
            });
            manifest.Approved = true;
        }
        foreach (var c in CatArgs(args, "--character"))
            if (!manifest.Characters.Contains(c)) manifest.Characters.Add(c);

        if (manifest.Videos.Count == 0)
        {
            Directory.CreateDirectory(catalogDir);
            manifest = await builder.ProposeAsync(series, catOpt, catalogDir, catCts.Token);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await File.WriteAllTextAsync(manifestPath, manifest.ToJson());
        if (!manifest.Approved)
        {
            Log.Warning("Manifiesto propuesto con {N} videos: {Path}. Revisalo (oficiales, sin subtítulos quemados), " +
                        "poné \"approved\": true y volvé a correr.", manifest.Videos.Count, manifestPath);
            return;
        }
        if (!catAi.IsConfigured && catOpt.MaxCalls > 0)
            throw new InvalidOperationException("Falta la key de Gemini: Ai__ApiKey (o --max-calls 0 para solo bajar y cortar)");
        await builder.BuildAsync(manifest, catalogDir, catOpt, catCts.Token);
    }
    catch (Exception ex)
    {
        Log.Fatal(ex, "Catálogo de YouTube falló");
        Environment.ExitCode = 1;
    }
    finally
    {
        await Log.CloseAndFlushAsync();
    }
    return;
}

// ── Prototipo de video para YouTube (one-shot, sin DB) ───────────────────────
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --youtube
//          --topic "La historia de Frieren"  [--anime "Frieren"]  [--source <url>]…
//          [--minutes 3] [--out <dir>] [--voice es-MX-JorgeNeural] [--rate +0%]
//          [--tts "python -m edge_tts"] [--model gemini-2.5-flash]
//        o, para re-renderizar un plan.json editado a mano sin gastar Gemini:
//          --youtube --plan <dir>/plan.json [--anime "Frieren"] [--out <dir>]
//        voz clonada (Qwen3-TTS; usar rutas ABSOLUTAS):
//          --voice-ref ref.wav --voice-ref-text ref.txt [--style transcripcion.txt]
//          [--qwen-backend kaggle|space] [--qwen-model 1.7B|0.6B] [--python python]
//          kaggle (default): GPU T4 gratis, necesita KAGGLE_API_TOKEN y `pip install kaggle`.
//          space: Space de Hugging Face, necesita HF_TOKEN; la cuota gratis da para ~3 escenas.
//          (los textos aceptan una ruta a archivo o el texto directo)
// Fuentes (AniList + Wikipedia + URLs) → 2 llamadas a Gemini (guion, storyboard)
// → voz (Edge TTS es-MX o clon Qwen3) → imágenes (arte oficial / Pollinations)
// → FFmpeg → video.mp4. Todo gratis. Necesita Ai__ApiKey salvo con --plan. No sube nada.
// La grabación de referencia NUNCA va al repo (es público): dejarla en youtube-output/.
if (args.Contains("--youtube"))
{
    Log.Logger = new LoggerConfiguration()
        .MinimumLevel.Override("System.Net.Http", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
        .WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss} {Level:u3} {Message:lj}{NewLine}{Exception}")
        .CreateLogger();

    static string? YtArg(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }

    try
    {
        var ytBuilder = Host.CreateApplicationBuilder(args);
        ytBuilder.Services.AddSerilog(Log.Logger);

        var ytAi = new AnimeIndex.Scraper.Infrastructure.AiRewrite.AiSettings();
        ytBuilder.Configuration.GetSection("Ai").Bind(ytAi);
        // El guion largo necesita el modelo bueno; flash-lite (el default de las noticias) se queda corto.
        // gemini-2.5-flash está dado de baja y Google lo redirige a 3.5-flash-lite (docs, 16-dic-2026):
        // respondía en 3 s y resumía. Comparados con el mismo brief el 17-dic-2026 (corridas 49968601841 y
        // 49970372406), 4-hydrogen respeta mejor el tono y el orden de las pistas. Los dos son gratis.
        ytAi.Model = YtArg(args, "--model") ?? "gemini-4-hydrogen";
        ytAi.FallbackModel = "gemini-3.8-flash";
        ytBuilder.Services.AddSingleton(ytAi);

        ytBuilder.Services.AddHttpClient("gemini", c => c.Timeout = TimeSpan.FromMinutes(8));
        ytBuilder.Services.AddHttpClient("youtube-research", c =>
        {
            c.Timeout = TimeSpan.FromSeconds(150);
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SheicobAnimeBot/1.0 (video research)");
            // Sin Accept, el CDN de Fandom (static.wikia.nocookie.net) responde 403;
            // curl manda "*/*" por defecto y pasa (verificado el 24-nov-2026).
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        });
        ytBuilder.Services.AddHttpClient("pollinations", c => c.Timeout = TimeSpan.FromMinutes(2));
        ytBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.AiRewrite.GeminiClient>();
        ytBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.YouTube.VideoResearchService>();
        ytBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.YouTube.VideoScriptService>();
        ytBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.YouTube.VisualSearchService>();
        ytBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.YouTube.MentionImageService>();
        ytBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.YouTube.MentionDetector>();
        ytBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.YouTube.VideoRenderService>();
        ytBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.YouTube.ShotDirector>();
        ytBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.YouTube.PopPlanner>();
        ytBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.YouTube.PosterPlanner>();

        await using var ytScope = ytBuilder.Build().Services.CreateAsyncScope();
        var sp = ytScope.ServiceProvider;
        // --timeout <min>: tope de la corrida entera (60 por defecto). Un video de 10 min
        // con el montaje dinámico se pasa en local: 30 min de montaje más el mux final.
        var ytTimeout = int.TryParse(YtArg(args, "--timeout"), out var tm) ? Math.Clamp(tm, 10, 360) : 60;
        using var ytCts = new CancellationTokenSource(TimeSpan.FromMinutes(ytTimeout));

        var topic = YtArg(args, "--topic");
        var anime = YtArg(args, "--anime");
        var planPath = YtArg(args, "--plan");
        var minutes = int.TryParse(YtArg(args, "--minutes"), out var m) ? Math.Clamp(m, 1, 15) : 3;
        var urls = args.Select((a, i) => (a, i))
            .Where(x => x.a == "--source" && x.i + 1 < args.Length)
            .Select(x => args[x.i + 1]).ToList();
        var outDir = YtArg(args, "--out")
            ?? (planPath is not null ? Path.GetDirectoryName(Path.GetFullPath(planPath))! : null)
            ?? Path.Combine("youtube-output", DateTime.Now.ToString("yyyyMMdd-HHmmss"));

        // Los textos largos (transcripciones) pueden venir como ruta a un archivo.
        // Ojo: `dotnet run --project` resuelve las rutas relativas desde la carpeta
        // del proyecto; una ruta a .txt que no existe es un error, no texto literal.
        static string? TextOrFile(string? v)
        {
            if (v is null) return null;
            if (File.Exists(v)) return File.ReadAllText(v).Trim();
            if (v.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                throw new FileNotFoundException($"No existe {Path.GetFullPath(v)} — usá una ruta absoluta");
            return v;
        }
        var voiceRef = YtArg(args, "--voice-ref");
        if (voiceRef is not null && !File.Exists(voiceRef))
            throw new FileNotFoundException($"No existe la referencia de voz {Path.GetFullPath(voiceRef)} — usá una ruta absoluta");
        var voiceRefText = TextOrFile(YtArg(args, "--voice-ref-text"));

        var research = sp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.YouTube.VideoResearchService>();
        var visuals = sp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.YouTube.VisualSearchService>();
        AnimeIndex.Scraper.Infrastructure.YouTube.VideoPlan plan;
        AnimeIndex.Scraper.Infrastructure.YouTube.VideoResearch? found = null;

        // Wiki de la serie (descubierta desde el nombre) y personajes de AniList:
        // de ahí salen las imágenes de cada toma y artículos para el guion. Un plan
        // con tomas ancladas ya no la usa (las imágenes salen de AniList, Wikipedia y
        // el metraje oficial): re-renderizarlo con --plan no la consulta.
        var planNeedsWiki = planPath is null || !System.Text.RegularExpressions.Regex.IsMatch(
            await File.ReadAllTextAsync(planPath), "\"shots\"\\s*:\\s*\\[\\s*\\{");
        if ((anime is not null || topic is not null) && planNeedsWiki)
            await visuals.InitAsync(new[] { anime, topic }.OfType<string>(), anime, ytCts.Token);

        // --clip <url>: video fuente para los clips (el del reel, un PV, un MV);
        // reemplaza al tráiler de AniList.
        var clipUrl = YtArg(args, "--clip");

        if (planPath is not null)
        {
            plan = AnimeIndex.Scraper.Infrastructure.YouTube.VideoPlan.Parse(await File.ReadAllTextAsync(planPath));
            if (anime is not null)
                found = await research.GatherAsync(anime, anime, [], ytCts.Token); // solo por el arte oficial
        }
        else
        {
            if (string.IsNullOrWhiteSpace(topic))
                throw new ArgumentException("--youtube necesita --topic \"...\" (o --plan <plan.json>)");
            if (!ytAi.IsConfigured)
                throw new InvalidOperationException("Falta la key de Gemini: Ai__ApiKey (o --plan para no usar IA)");

            found = await research.GatherAsync(topic, anime, urls, ytCts.Token);
            found.Sources.AddRange(await visuals.WikiArticlesAsync(topic, 3, ytCts.Token));

            // --comments <ig-comments.json>: lo que dijo la gente en el reel (salida de --ig-comments).
            List<string>? comments = null;
            if (YtArg(args, "--comments") is { } commentsPath && File.Exists(commentsPath))
            {
                using var cdoc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(commentsPath));
                comments = cdoc.RootElement.EnumerateArray()
                    .Select(c => c.GetProperty("text").GetString() ?? "")
                    .Where(t => t.Trim().Length > 3).ToList();
                Log.Information("Comentarios del público para el guion: {N}", comments.Count);
            }

            plan = await sp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.YouTube.VideoScriptService>()
                .WriteAsync(found, minutes, hasKeyArt: found.CoverImageUrl is not null, ytCts.Token,
                    styleExample: TextOrFile(YtArg(args, "--style")) ?? voiceRefText,
                    wordsPerMinute: voiceRef is not null ? 200 : 150,
                    comments: comments,
                    // --guide youtube/GUIA_VIDEO.md: reglas aprendidas revisando videos.
                    guide: TextOrFile(YtArg(args, "--guide")),
                    // --brief youtube/briefs/<tema>.md: enfoque, datos y lo que discute la gente.
                    brief: TextOrFile(YtArg(args, "--brief")));
        }
        if (clipUrl is not null)
            found = (found ?? new AnimeIndex.Scraper.Infrastructure.YouTube.VideoResearch(topic ?? anime ?? "", [], null, null))
                with { TrailerUrl = clipUrl };

        // --glossary youtube/pronunciations.json: cómo dice la voz los nombres
        // extranjeros; pisa lo que sugirió Gemini (usar ruta absoluta).
        plan.MergeGlossary(YtArg(args, "--glossary"));
        if (plan.Pronunciations.Count > 0)
            Log.Information("Pronunciación: {N} términos ({Sample})", plan.Pronunciations.Count,
                string.Join(", ", plan.Pronunciations.Take(6).Select(p => $"{p.Key}→{p.Value}")));

        // Lo que se nombra, se ve: reconoce en la narración cada nombre, fecha, cifra y
        // cita, y le asigna su toma anclada (completa lo que Gemini no marcó).
        // Deja mentions_report.md. --no-mentions lo apaga.
        // Con catálogo no corre: el director ya decide qué se ve en cada frase. Corriendo
        // después le agregó 146 tomas encima, 84 de ellas tarjetas como «Pues» (28-nov-2026).
        if (!args.Contains("--no-mentions") && YtArg(args, "--catalog") is null)
        {
            Directory.CreateDirectory(outDir);
            await sp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.YouTube.MentionDetector>()
                .AnnotateAsync(plan, anime, Path.GetFullPath(outDir), ytCts.Token);
        }

        // --catalog <dir>: catálogo de planos de la serie (salida de --youtube-catalog).
        // El director elige, frase por frase, el plano que muestra lo que se dice y
        // marca los huecos (1-3 llamadas a Gemini). Un plan que ya trae sus planos
        // ("catalog" en plan.json) no lo vuelve a llamar, salvo con --redirect.
        AnimeIndex.Scraper.Infrastructure.YouTube.SeriesCatalog? catalog = null;
        if (YtArg(args, "--catalog") is { } catalogDir)
        {
            catalog = AnimeIndex.Scraper.Infrastructure.YouTube.SeriesCatalog.Load(catalogDir);
            Log.Information("Catálogo {Series}: {Usable} planos usables de {Shots}", catalog.Series,
                catalog.Usable.Count(), catalog.Shots.Count);
            Directory.CreateDirectory(outDir);
            // --redirect-scenes 128-148: vuelve a elegir solo esas escenas (una llamada cada 40).
            (int, int)? redirect = YtArg(args, "--redirect-scenes")?.Split('-') is [var first, var last]
                ? (int.Parse(first, System.Globalization.CultureInfo.InvariantCulture), int.Parse(last, System.Globalization.CultureInfo.InvariantCulture)) : null;
            if (plan.Catalog is null || redirect is not null || args.Contains("--redirect"))
            {
                if (!ytAi.IsConfigured)
                    throw new InvalidOperationException("El director necesita la key de Gemini (Ai__ApiKey)");
                var outcome = await sp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.YouTube.ShotDirector>()
                    .DirectAsync(plan, catalog, ytCts.Token, plan.Catalog is null ? null : redirect);
                // Carteles (logos, notas, premios, portadas) encima del metraje, cuando se los nombra.
                if (redirect is null)
                    await sp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.YouTube.PopPlanner>()
                    .PlanAsync(plan, catalog.Series, ytCts.Token);
                // director.md lo reescribe el render (con el tiempo de cada toma); las
                // correcciones de la validación quedan aparte.
                var report = AnimeIndex.Scraper.Infrastructure.YouTube.ShotDirector.Report(plan, catalog, outcome.Issues);
                await File.WriteAllTextAsync(Path.Combine(outDir, "director.md"), report);
                var corrections = report.IndexOf("## Correcciones", StringComparison.Ordinal);
                await File.WriteAllTextAsync(Path.Combine(outDir, "director_validacion.md"),
                    corrections >= 0 ? report[corrections..] : "Sin correcciones.\n");
                await File.WriteAllTextAsync(Path.Combine(outDir, "plan.json"), plan.ToJson());
            }
            else
            {
                var checkedPlan = AnimeIndex.Scraper.Infrastructure.YouTube.ShotDirector.Revalidate(plan, catalog);
                Log.Information("El plan ya trae los planos del director ({Series}): no se lo vuelve a llamar. {Planos} planos, {Fixes} corregidos al revalidar",
                    plan.Catalog, checkedPlan.Planos, checkedPlan.Issues.Count);
                foreach (var x in checkedPlan.Issues) Log.Debug("esc {Scene} «{At}» {Show}: {Problem}", x.Scene, x.At, x.Show, x.Problem);
            }
        }

        // Miniaturas estilo afiche: qué planos y qué textos (una llamada; queda en el plan).
        if (catalog is not null && ytAi.IsConfigured && plan.Thumbnail?.Posters is not { Count: > 0 })
        {
            await sp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.YouTube.PosterPlanner>().PlanAsync(plan, catalog, ytCts.Token);
            await File.WriteAllTextAsync(Path.Combine(outDir, "plan.json"), plan.ToJson());
        }

        // --director-only: el plan con las tomas del director y director.md, sin render.
        if (args.Contains("--director-only"))
        {
            Log.Information("Director listo: {Dir}", Path.GetFullPath(outDir));
            return;
        }

        // --thumbnail-only: solo las miniaturas del plan (para iterar el diseño).
        if (args.Contains("--thumbnail-only"))
        {
            await sp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.YouTube.VideoRenderService>()
                .RenderThumbnailsAsync(plan, found, catalog, outDir, ytCts.Token);
            return;
        }

        // --plan-only: solo el guion (primer job del workflow youtube-video.yml;
        // la voz la generan después varios runners en paralelo).
        if (args.Contains("--plan-only"))
        {
            Directory.CreateDirectory(outDir);
            var planOut = Path.Combine(outDir, "plan.json");
            await File.WriteAllTextAsync(planOut, plan.ToJson());
            Log.Information("Plan listo: {Path} ({Scenes} escenas)", planOut, plan.Scenes.Count);
            return;
        }

        var options = new AnimeIndex.Scraper.Infrastructure.YouTube.VideoRenderOptions(
            OutputDir: outDir,
            Voice: YtArg(args, "--voice") ?? "es-MX-JorgeNeural",
            Rate: YtArg(args, "--rate") ?? "+0%",
            TtsCommand: YtArg(args, "--tts") ?? "edge-tts",
            CloneRef: voiceRef,
            CloneRefText: voiceRefText,
            QwenModel: YtArg(args, "--qwen-model") ?? "1.7B",
            PythonCommand: YtArg(args, "--python") ?? "python",
            QwenBackend: YtArg(args, "--qwen-backend") ?? "kaggle",
            YtDlpCommand: YtArg(args, "--yt-dlp") ?? "yt-dlp",
            // Python con torch + open_clip para elegir fotogramas por descripción (Scripts/frame_match.py).
            MatcherPython: YtArg(args, "--matcher-python") ?? "python",
            // En CI: sin tiempos reales por palabra el render falla, en vez de estimar por letras.
            RequireWordTimes: args.Contains("--require-word-times"),
            // ~3,5 s para videos largos; el Short de referencia corta cada 1–1,5 s.
            ShotSeconds: double.TryParse(YtArg(args, "--shot-seconds"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var shotSecs) ? Math.Clamp(shotSecs, 0.8, 15) : 3.5,
            // Música de fondo CC BY bajo la voz: --music-volume 0.2 (≈ −14 dB), --no-music la apaga.
            MusicVolume: args.Contains("--no-music") ? 0
                : double.TryParse(YtArg(args, "--music-volume"), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var musicVol)
                    ? Math.Clamp(musicVol, 0, 1) : AnimeIndex.Scraper.Infrastructure.YouTube.VideoMusic.DefaultVolume,
            Catalog: catalog,
            // --voice-tempo 0.92: velocidad de la voz clonada (atempo, sin cambiar el tono).
            // Qwen lee a ~204 palabras/min; para explicar con calma, ~185.
            VoiceTempo: double.TryParse(YtArg(args, "--voice-tempo"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var tempo) ? Math.Clamp(tempo, 0.8, 1.1) : 1.0);
        await sp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.YouTube.VideoRenderService>()
            .RenderAsync(plan, found, options, ytCts.Token);
    }
    catch (Exception ex)
    {
        Log.Fatal(ex, "Prototipo de YouTube falló");
        Environment.ExitCode = 1;
    }
    finally
    {
        await Log.CloseAndFlushAsync();
    }
    return;
}

// ── Subida del video renderizado al canal de YouTube ─────────────────────────
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --youtube-upload <dir>
//          [--plan <dir>/plan.json] [--video <dir>/video.mp4] [--thumbnail <dir>/thumbnail.jpg]
//          [--playlist "Teorías de anime"] [--privacy private|unlisted|public] [--no-music]
// Necesita YouTube__ClientId, YouTube__ClientSecret y YouTube__RefreshToken.
// Deja <dir>/youtube-upload.json con el id del video. Sin auditoría de la API,
// YouTube deja privado todo lo que se sube así: publicarlo a mano en Studio.
if (args.Contains("--youtube-upload"))
{
    Log.Logger = new LoggerConfiguration()
        .MinimumLevel.Override("System.Net.Http", Serilog.Events.LogEventLevel.Warning)
        .WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss} {Level:u3} {Message:lj}{NewLine}{Exception}")
        .CreateLogger();

    static string? UpArg(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }

    try
    {
        var dir = UpArg(args, "--youtube-upload") ?? ".";
        var planPath = UpArg(args, "--plan") ?? Path.Combine(dir, "plan.json");
        var videoPath = UpArg(args, "--video") ?? Path.Combine(dir, "video.mp4");
        var thumbPath = UpArg(args, "--thumbnail") ?? Path.Combine(dir, "thumbnail.jpg");

        var ytSettings = new AnimeIndex.Scraper.Infrastructure.YouTube.YouTubeSettings();
        new ConfigurationBuilder().AddEnvironmentVariables().Build().GetSection("YouTube").Bind(ytSettings);
        if (UpArg(args, "--privacy") is { Length: > 0 } privacy) ytSettings.PrivacyStatus = privacy;

        var plan = AnimeIndex.Scraper.Infrastructure.YouTube.VideoPlan.Parse(await File.ReadAllTextAsync(planPath));
        // El render elige los temas igual (mood + título): los créditos CC BY coinciden con lo que suena.
        var music = args.Contains("--no-music")
            ? []
            : AnimeIndex.Scraper.Infrastructure.YouTube.VideoMusic.PickTracks(plan.Mood, plan.Title, count: 3);
        var resource = AnimeIndex.Scraper.Infrastructure.YouTube.YouTubeMetadata.Build(plan, ytSettings, music);
        var playlist = AnimeIndex.Scraper.Infrastructure.YouTube.YouTubeMetadata.PickPlaylist(plan, UpArg(args, "--playlist"));
        Log.Information("Subiendo \"{Title}\" ({Privacy}) → playlist \"{Playlist}\"",
            resource.Snippet.Title, resource.Status.PrivacyStatus, playlist);

        var upServices = new ServiceCollection();
        upServices.AddSerilog(Log.Logger);
        upServices.AddHttpClient(AnimeIndex.Scraper.Infrastructure.YouTube.YouTubeUploadService.HttpClientName,
            c => c.Timeout = TimeSpan.FromMinutes(30));
        upServices.AddSingleton(ytSettings);
        upServices.AddSingleton<AnimeIndex.Scraper.Infrastructure.YouTube.YouTubeUploadService>();
        await using var upSp = upServices.BuildServiceProvider();

        using var upCts = new CancellationTokenSource(TimeSpan.FromMinutes(45));
        var result = await upSp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.YouTube.YouTubeUploadService>()
            .UploadAsync(videoPath, thumbPath, resource, playlist, upCts.Token);

        await File.WriteAllTextAsync(Path.Combine(dir, "youtube-upload.json"), System.Text.Json.JsonSerializer.Serialize(
            new { videoId = result.VideoId, url = result.Url, privacy = result.PrivacyStatus, thumbnail = result.ThumbnailSet, playlist = result.Playlist },
            new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
        Log.Information("Listo: {Url} · miniatura {Thumb} · playlist {Playlist}",
            result.Url, result.ThumbnailSet ? "sí" : "no", result.Playlist ?? "ninguna");
    }
    catch (Exception ex)
    {
        Log.Fatal(ex, "Subida a YouTube falló");
        Environment.ExitCode = 1;
    }
    finally
    {
        await Log.CloseAndFlushAsync();
    }
    return;
}

// ── Anime news pipeline (lightweight, no Hangfire) ───────────────────────────
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --news
// Designed for a dedicated GHA workflow that runs every hour.
// Fetches RSS, scrapes full articles, posts 1 item to Instagram, exits.
if (args.Contains("--news"))
{
    Log.Logger = new LoggerConfiguration()
        .WriteTo.Console(new JsonFormatter())
        .CreateBootstrapLogger();

    try
    {
        var newsBuilder = Host.CreateApplicationBuilder(args);

        newsBuilder.Services.AddSerilog((_, lc) => lc
            .ReadFrom.Configuration(newsBuilder.Configuration)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Service", "news")
            .WriteTo.Console(new JsonFormatter()));

        // DB
        // appsettings.json has DefaultConnection="" (empty string, not null) — must use IsNullOrEmpty.
        // The ?? operator doesn't help here: "" ?? fallback returns "", skipping the fallback.
        var newsConnStr = newsBuilder.Configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrEmpty(newsConnStr))
            newsConnStr = newsBuilder.Configuration["DATABASE_URL"];
        if (string.IsNullOrEmpty(newsConnStr))
            throw new InvalidOperationException("Missing DATABASE_URL / ConnectionStrings:DefaultConnection");
        newsConnStr = NormalizePostgresConnectionString(newsConnStr);
        newsBuilder.Services.AddDbContext<AppDbContext>(opts =>
            opts.UseNpgsql(newsConnStr, o => o.EnableRetryOnFailure(3)));

        // Settings
        var newsIgSettings = new AnimeIndex.Scraper.Infrastructure.Instagram.InstagramSettings();
        newsBuilder.Configuration.GetSection("Instagram").Bind(newsIgSettings);
        newsBuilder.Services.AddSingleton(newsIgSettings);

        var newsSettings = new AnimeIndex.Scraper.Infrastructure.AnimeNewsSettings();
        newsBuilder.Configuration.GetSection("AnimeNews").Bind(newsSettings);
        newsBuilder.Services.AddSingleton(newsSettings);

        var newsAiSettings = new AnimeIndex.Scraper.Infrastructure.AiRewrite.AiSettings();
        newsBuilder.Configuration.GetSection("Ai").Bind(newsAiSettings);
        newsBuilder.Services.AddSingleton(newsAiSettings);

        // HTTP clients
        newsBuilder.Services.AddHttpClient("news-rss", c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (compatible; SheicobAnime-NewsBot/1.0)");
        });
        newsBuilder.Services.AddHttpClient("instagram-graph", c => c.Timeout = TimeSpan.FromSeconds(30));
        newsBuilder.Services.AddHttpClient("probe", c => c.Timeout = TimeSpan.FromSeconds(15));
        newsBuilder.Services.AddHttpClient("gemini", c => c.Timeout = TimeSpan.FromSeconds(60));

        // Services
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.AnimeNewsFeedService>();
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.OfficialChannelFeedService>();
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.AiRewrite.GeminiClient>();
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.AiRewrite.NewsRewriteService>();
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.AnimeNewsImageService>();
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.MetaGraphApiClient>();
        // Reel diario de noticias: motion card (ffmpeg) + música por mood (IA)
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.InstagramVideoService>();
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.SunoMusicGenerator>();
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.ReelMusicService>();
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.TrailerDownloadService>();
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.AnimeNewsPublisherService>();
        newsBuilder.Services.AddScoped<AnimeIndex.Scraper.Jobs.AnimeNewsJob>();

        var newsApp = newsBuilder.Build();
        // Run as one-shot: migrate → run job → exit
        await using var newsScope = newsApp.Services.CreateAsyncScope();
        // Apply pending migrations (creates anime_news_items if it doesn't exist yet)
        var newsDb = newsScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await newsDb.Database.MigrateAsync();

        // Sin token válido no se publica nada, pero la corrida igual buscaba
        // video, renderizaba y recién ahí Meta la rechazaba — y salía en verde.
        // Nov-2026: tres días sin publicar sin que nadie se enterara. Cortar acá
        // y en rojo: GitHub manda el mail de workflow fallido el mismo día.
        if (!string.IsNullOrWhiteSpace(newsIgSettings.AccessToken))
        {
            var newsGraph = newsScope.ServiceProvider
                .GetRequiredService<AnimeIndex.Scraper.Infrastructure.Instagram.MetaGraphApiClient>();
            var tokenDays = await newsGraph.GetTokenExpiryDaysAsync();
            if (tokenDays <= 0)
            {
                Log.Error("Instagram: Meta rechaza INSTAGRAM_ACCESS_TOKEN (vencido, revocado o inválido). " +
                          "Corrida cortada antes de buscar videos: generar un token nuevo del System User " +
                          "en Meta Business Suite y actualizar el secret.");
                Environment.ExitCode = 1;
                return;
            }
            if (tokenDays < 10)
                Log.Warning("Instagram: INSTAGRAM_ACCESS_TOKEN vence en {Days:F1} días", tokenDays);
        }

        var newsJob = newsScope.ServiceProvider.GetRequiredService<AnimeIndex.Scraper.Jobs.AnimeNewsJob>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(8)); // safety timeout
        await newsJob.RunAsync(cts.Token);
    }
    catch (Exception ex)
    {
        Log.Fatal(ex, "News pipeline terminated unexpectedly");
        throw;
    }
    finally
    {
        await Log.CloseAndFlushAsync();
    }
    return;
}

// ── Sincronizar métricas de los reels a la DB (one-shot, workflow semanal) ──
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --insights-sync [dias]
//
// Cierra el loop entre publicar y medir. El export a CSV (--insights) baja las
// ~800 piezas de la cuenta pero NO sabe qué noticia era cada una, así que
// responder "¿qué tipo de titular funciona?" pedía cruzar el CSV contra los logs
// a mano. Y como cada medición costaba una corrida manual de 8 minutos, se medía
// cada varios meses y en el medio se publicaban 7 piezas por día a ciegas.
//
// Esto guarda las métricas AL LADO del titular que las produjo, en
// anime_news_items. A partir de ahí cada pregunta futura es una query — y el
// selector de la noticia del día hace few-shot con nuestros propios resultados.
if (args.Contains("--insights-sync"))
{
    Log.Logger = new LoggerConfiguration()
        .WriteTo.Console(new JsonFormatter())
        .CreateBootstrapLogger();

    try
    {
        var syncIdx = Array.IndexOf(args, "--insights-sync");
        var syncDays = args.Length > syncIdx + 1 && int.TryParse(args[syncIdx + 1], out var sd) ? sd : 60;

        var syncHost = Host.CreateApplicationBuilder(args);

        syncHost.Services.AddSerilog((_, lc) => lc
            .ReadFrom.Configuration(syncHost.Configuration)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Service", "insights-sync")
            .WriteTo.Console(new JsonFormatter()));

        var syncConnStr = syncHost.Configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrEmpty(syncConnStr))
            syncConnStr = syncHost.Configuration["DATABASE_URL"];
        if (string.IsNullOrEmpty(syncConnStr))
            throw new InvalidOperationException("Missing DATABASE_URL / ConnectionStrings:DefaultConnection");
        syncConnStr = NormalizePostgresConnectionString(syncConnStr);
        syncHost.Services.AddDbContext<AppDbContext>(opts =>
            opts.UseNpgsql(syncConnStr, o => o.EnableRetryOnFailure(3)));

        var syncIgSettings = new AnimeIndex.Scraper.Infrastructure.Instagram.InstagramSettings();
        syncHost.Configuration.GetSection("Instagram").Bind(syncIgSettings);
        syncHost.Services.AddSingleton(syncIgSettings);

        syncHost.Services.AddHttpClient();
        // El insights service pide este cliente por nombre; sin registrarlo sale
        // con el timeout por defecto de 100 s en vez de 30.
        syncHost.Services.AddHttpClient("instagram-graph", c => c.Timeout = TimeSpan.FromSeconds(30));
        syncHost.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.InstagramInsightsService>();
        syncHost.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.NewsInsightsSyncService>();

        var syncApp = syncHost.Build();
        await using var syncScope = syncApp.Services.CreateAsyncScope();

        // Migrar: la corrida que estrena las columnas de métricas puede ser esta
        // y no la de --news.
        var syncDb = syncScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await syncDb.Database.MigrateAsync();

        var syncSvc = syncScope.ServiceProvider
            .GetRequiredService<AnimeIndex.Scraper.Infrastructure.Instagram.NewsInsightsSyncService>();
        using var syncCts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        await syncSvc.SyncAsync(syncDays, syncCts.Token);

        // Resumen legible en los logs: sin esto la corrida deja solo un contador
        // y hay que abrir la DB para saber si algo cambió.
        Console.WriteLine("Resumen: " + await syncSvc.SummaryAsync(syncDays, syncCts.Token));
    }
    catch (Exception ex)
    {
        Log.Fatal(ex, "Insights sync terminated unexpectedly");
        throw;
    }
    finally
    {
        await Log.CloseAndFlushAsync();
    }
    return;
}

// ── IMDb/TMDB linking (one-shot, dedicated daily workflow) ──
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --imdb
// Resolves series→TMDB→episode IMDb ids and refreshes IMDb ratings (best-effort).
if (args.Contains("--imdb"))
{
    Log.Logger = new LoggerConfiguration()
        .WriteTo.Console(new JsonFormatter())
        .CreateBootstrapLogger();

    try
    {
        var imdbHost = Host.CreateApplicationBuilder(args);

        imdbHost.Services.AddSerilog((_, lc) => lc
            .ReadFrom.Configuration(imdbHost.Configuration)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Service", "imdb")
            .WriteTo.Console(new JsonFormatter()));

        var imdbConnStr = imdbHost.Configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrEmpty(imdbConnStr))
            imdbConnStr = imdbHost.Configuration["DATABASE_URL"];
        if (string.IsNullOrEmpty(imdbConnStr))
            throw new InvalidOperationException("Missing DATABASE_URL / ConnectionStrings:DefaultConnection");
        imdbConnStr = NormalizePostgresConnectionString(imdbConnStr);
        imdbHost.Services.AddDbContext<AppDbContext>(opts =>
            opts.UseNpgsql(imdbConnStr, o => o.EnableRetryOnFailure(3)));

        var imdbSettings = new AnimeIndex.Scraper.Infrastructure.Imdb.ImdbSettings();
        imdbHost.Configuration.GetSection("Imdb").Bind(imdbSettings);
        imdbHost.Services.AddSingleton(imdbSettings);

        imdbHost.Services.AddHttpClient("imdb", c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SheicobAnime-ImdbBot/1.0");
        });
        imdbHost.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Imdb.ImdbLinkResolverService>();

        var imdbApp = imdbHost.Build();
        await using var imdbScope = imdbApp.Services.CreateAsyncScope();
        var resolver = imdbScope.ServiceProvider
            .GetRequiredService<AnimeIndex.Scraper.Infrastructure.Imdb.ImdbLinkResolverService>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15)); // safety timeout
        await resolver.RunAsync(cts.Token);
    }
    catch (Exception ex)
    {
        Log.Fatal(ex, "IMDb linking terminated unexpectedly");
        throw;
    }
    finally
    {
        await Log.CloseAndFlushAsync();
    }
    return;
}

// ── Per-series import from a chosen source (one-shot, manual workflow) ──
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --import --source animeav1 --query "Frieren"
//   optional: --slug <slug> (skip search and import that exact series)
//             --no-upload   (only store the source embeds, don't upload to our host)
// Backs the import-series.yml workflow_dispatch: type the series name, hit Run.
if (args.Contains("--import"))
{
    Log.Logger = new LoggerConfiguration()
        .WriteTo.Console(new JsonFormatter())
        .CreateBootstrapLogger();

    // Reads the value following a flag, e.g. ArgValue("--query") for `--query "Frieren"`.
    static string? ArgValue(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }

    try
    {
        var importHost = Host.CreateApplicationBuilder(args);

        importHost.Services.AddSerilog((_, lc) => lc
            .ReadFrom.Configuration(importHost.Configuration)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Service", "import")
            .WriteTo.Console(new JsonFormatter()));

        // DB (same fallback chain as the --news / --imdb one-shots)
        var importConnStr = importHost.Configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrEmpty(importConnStr))
            importConnStr = importHost.Configuration["DATABASE_URL"];
        if (string.IsNullOrEmpty(importConnStr))
            throw new InvalidOperationException("Missing DATABASE_URL / ConnectionStrings:DefaultConnection");
        importConnStr = NormalizePostgresConnectionString(importConnStr);
        importHost.Services.AddDbContext<AppDbContext>(opts =>
            opts.UseNpgsql(importConnStr, o => o.EnableRetryOnFailure(3)));

        // Source importer(s) + orchestrator + frontend cache purge
        importHost.Services.AddHttpClient(); // default client used by SiteRevalidationService
        importHost.Services.AddHttpClient("animeav1", c =>
        {
            c.Timeout = TimeSpan.FromSeconds(30);
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "es-419,es;q=0.9,en;q=0.5");
        });
        importHost.Services.AddScoped<UpsertPipelineService>();
        importHost.Services.AddScoped<SiteRevalidationService>();
        importHost.Services.AddScoped<ISeriesImporter, AnimeAv1Importer>();
        importHost.Services.AddScoped<SeriesImportService>();

        // Upload chain (SeekStreaming + own hosts) — registered ONLY when an API key
        // exists, because SeekStreamingClient throws without one. The orchestrator
        // resolves SeekStreamingUploadService lazily and skips uploads when absent.
        var wantsUpload = !args.Contains("--no-upload");
        var hasSeekKey = !string.IsNullOrEmpty(importHost.Configuration["SeekStreaming:ApiKey"]);
        if (wantsUpload && hasSeekKey)
        {
            importHost.Services.AddHttpClient("resolver", c =>
            {
                c.Timeout = TimeSpan.FromSeconds(30);
                c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            });
            importHost.Services.AddHttpClient("seekstreaming", c =>
            {
                c.BaseAddress = new Uri("https://seekstreaming.com");
                c.Timeout = TimeSpan.FromSeconds(30);
            });
            importHost.Services.AddHttpClient("seek-download", c =>
            {
                c.Timeout = TimeSpan.FromMinutes(90);
                c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            });
            importHost.Services.AddHttpClient("seek-tus", c => c.Timeout = TimeSpan.FromMinutes(90));
            importHost.Services.AddHttpClient("multihost", c => c.Timeout = TimeSpan.FromMinutes(90));

            importHost.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.VoeResolver>();
            importHost.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.Mp4UploadResolver>();
            importHost.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.OkruResolver>();
            importHost.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.StreamwishResolver>();
            importHost.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.VidhideResolver>();
            importHost.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.MediafireResolver>();
            importHost.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.MixdropResolver>();
            importHost.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.StreamtapeResolver>();
            importHost.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.ResolverRegistry>();

            importHost.Services.AddSingleton<SeekStreamingClient>();
            importHost.Services.AddSingleton<TusVideoUploader>();
            importHost.Services.AddScoped<MultiHostUploadService>();
            importHost.Services.AddScoped<SeekStreamingUploadService>();
        }
        else if (wantsUpload)
        {
            Log.Warning("Upload pedido pero falta SeekStreaming:ApiKey — solo se guardarán los embeds de la fuente.");
        }

        var importApp = importHost.Build();
        await using var importScope = importApp.Services.CreateAsyncScope();
        var importDb = importScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await importDb.Database.MigrateAsync();

        var source = ArgValue(args, "--source") ?? "animeav1";
        var query = ArgValue(args, "--query");
        var slug = ArgValue(args, "--slug");

        var importer = importScope.ServiceProvider.GetRequiredService<SeriesImportService>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30)); // safety timeout
        var summary = await importer.ImportAsync(source, query, slug, wantsUpload, cts.Token);

        if (summary.Success)
            Log.Information(
                "✅ Import OK: {Slug} \"{Title}\" — {Eps} episodios, {Mirrors} mirrors, {Uploaded} subidos",
                summary.Slug, summary.Title, summary.Episodes, summary.Mirrors, summary.Uploaded);
        else
        {
            Log.Error("❌ Import falló: {Message}", summary.Message);
            Environment.ExitCode = 1;
        }
    }
    catch (Exception ex)
    {
        Log.Fatal(ex, "Import pipeline terminated unexpectedly");
        throw;
    }
    finally
    {
        await Log.CloseAndFlushAsync();
    }
    return;
}

// ── Quick local image-generation test (no DB, no Hangfire, no Instagram creds) ──
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --images
// ── Probar el video embebido de las notas (sin DB ni Instagram) ──────────────
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --video-probe [N] [outDir]
// --official-probe [N] [outDir]: lo mismo para los canales oficiales japoneses
if (args.Contains("--video-probe") || args.Contains("--official-probe"))
{
    var official = args.Contains("--official-probe");
    var idx = Array.IndexOf(args, official ? "--official-probe" : "--video-probe");
    var count = args.Length > idx + 1 && int.TryParse(args[idx + 1], out var c) ? c : 10;
    // Fuera del repo por defecto: un `git add -A` no puede subir tráilers al repo público
    var outDir = args.Length > idx + 2 ? args[idx + 2] : Path.Combine(Path.GetTempPath(), "video-probe");

    await using var sp = new ServiceCollection()
        .AddLogging(b => b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; }))
        .AddHttpClient()
        .BuildServiceProvider();

    var probeHttp = sp.GetRequiredService<IHttpClientFactory>();
    var probeLogs = sp.GetRequiredService<ILoggerFactory>();
    if (official)
        await AnimeIndex.Scraper.Infrastructure.Instagram.OfficialProbe.RunAsync(probeHttp, probeLogs, count, outDir);
    else
        await AnimeIndex.Scraper.Infrastructure.Instagram.VideoProbe.RunAsync(probeHttp, probeLogs, count, outDir);
    return;
}

if (args.Contains("--images"))
{
    // If GEMINI_API_KEY is set in the local env, --images renders the fully AI-rewritten
    // posters; otherwise it falls back to clean heuristic content. Either way no DB/IG needed.
    var imagesAi = new AnimeIndex.Scraper.Infrastructure.AiRewrite.AiSettings
    {
        ApiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY")
              ?? Environment.GetEnvironmentVariable("Ai__ApiKey") ?? string.Empty,
    };

    await using var sp = new ServiceCollection()
        .AddLogging(b => b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; }))
        .AddHttpClient()
        .AddSingleton(imagesAi)
        .AddSingleton<AnimeIndex.Scraper.Infrastructure.AiRewrite.GeminiClient>()
        .AddSingleton<AnimeIndex.Scraper.Infrastructure.AiRewrite.NewsRewriteService>()
        .BuildServiceProvider();

    await AnimeIndex.Scraper.Infrastructure.Instagram.TestImageGenerator.RunAsync(
        sp.GetRequiredService<IHttpClientFactory>(),
        sp.GetRequiredService<ILoggerFactory>(),
        sp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.AiRewrite.NewsRewriteService>());
    return;
}

// ── Quick image-host upload smoke test (Cloudinary/imgbb, no DB/Hangfire) ──
// Usage: Instagram__CloudinaryCloudName=... Instagram__CloudinaryApiKey=... \
//        Instagram__CloudinaryApiSecret=... dotnet run --project scraper/AnimeIndex.Scraper -- --test-imagehost
// Uploads a tiny PNG via the same UploadImageAsync the publishers use and prints the URL.
// ── Exportar insights de Instagram (sin DB/Hangfire) ─────────────────────────
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --insights [dias] [salida.csv]
//
// Baja las metricas de cada pieza publicada y escribe un CSV. Existe porque
// hasta ahora se publicaba a ciegas: 7 piezas por dia y ningun dato de vuelta
// sobre que funciona. El CSV se puede abrir en una planilla o pasarselo a
// alguien para que lo analice — el token nunca sale de los secrets.
//
// El workflow .github/workflows/insights-export.yml lo corre y sube el CSV
// como artifact.
// ── Verificar los scopes del token de Instagram ──────────────────────────────
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --token-scopes
//
// Chequeo de 5 segundos antes de correr el export completo. Existe porque el
// export del 9-sep-2026 corrió 3 minutos para descubrir que al token le faltaba
// `instagram_manage_insights`: Meta deja LISTAR el media con el token de
// publicación y solo rechaza la lectura de métricas, así que el permiso que
// falta no se nota hasta la segunda llamada.
//
// Ojo con lo no-obvio: agregar el permiso en el dashboard NO alcanza. Los
// tokens ya emitidos NO lo heredan — hay que regenerar el token.
// ── Comentarios de un post de Instagram → JSON (insumo del guion de YouTube) ──
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --ig-comments <mediaId> <salida.json>
// Necesita Instagram__AccessToken con permiso de lectura de comentarios.
if (args.Contains("--ig-comments"))
{
    var idx = Array.IndexOf(args, "--ig-comments");
    var mediaId = idx + 1 < args.Length ? args[idx + 1] : null;
    var outPath = idx + 2 < args.Length ? args[idx + 2] : "ig-comments.json";
    if (string.IsNullOrWhiteSpace(mediaId))
    {
        Console.Error.WriteLine("Uso: --ig-comments <mediaId> <salida.json>");
        Environment.ExitCode = 1;
        return;
    }

    var igCom = new AnimeIndex.Scraper.Infrastructure.Instagram.InstagramSettings();
    new ConfigurationBuilder().AddEnvironmentVariables().Build().GetSection("Instagram").Bind(igCom);
    var comServices = new ServiceCollection();
    comServices.AddHttpClient("instagram-graph", c => c.Timeout = TimeSpan.FromSeconds(30));
    comServices.AddLogging();
    comServices.AddSingleton(igCom);
    comServices.AddSingleton<AnimeIndex.Scraper.Infrastructure.Instagram.MetaGraphApiClient>();
    await using var comSp = comServices.BuildServiceProvider();
    var graph = comSp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.Instagram.MetaGraphApiClient>();

    try
    {
        var comments = await graph.GetCommentsAsync(mediaId);
        var json = System.Text.Json.JsonSerializer.Serialize(
            comments.OrderByDescending(c => c.Likes).Select(c => new { text = c.Text, likes = c.Likes, at = c.At, replies = c.Replies }),
            new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        await File.WriteAllTextAsync(outPath, json);
        Console.WriteLine($"{comments.Count} comentarios de {mediaId} → {outPath}");
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine(ex.Message);
        Environment.ExitCode = 1;
    }
    return;
}

// ── Informe semanal de competidores de Instagram (sin DB/Hangfire) ───────────
// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --competitors [salida.html]
//
// Mira los reels de otras cuentas con la API oficial y manda el informe por
// Telegram a un chat PRIVADO. Con [salida.html] lo escribe ahí en vez de mandarlo.
//
// El repo es público y sus logs también: acá no se imprime ningún nombre de
// cuenta ni número. La lista vive en el secret IG_COMPETITORS.
if (args.Contains("--competitors"))
{
    var cfg = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    var igSet = new InstagramSettings();
    cfg.GetSection("Instagram").Bind(igSet);

    var outFile = args.ElementAtOrDefault(Array.IndexOf(args, "--competitors") + 1);
    var chatId = cfg["Competitors:TelegramChatId"];

    IReadOnlyList<string> rivals;
    try
    {
        rivals = CompetitorWatchService.ParseUsernames(cfg["Competitors:Accounts"]);
    }
    catch (ArgumentException ex)
    {
        Console.Error.WriteLine(ex.Message);
        Environment.ExitCode = 1;
        return;
    }

    // Sin configurar no es una falla: la medición propia ya corrió y sirve igual.
    if (rivals.Count == 0 || (outFile is null && string.IsNullOrWhiteSpace(chatId)))
    {
        Console.WriteLine("::warning::Informe de competidores sin enviar: falta el secret "
            + (rivals.Count == 0 ? "IG_COMPETITORS" : "TELEGRAM_OWNER_CHAT_ID"));
        return;
    }

    // El bot también publica en el canal público: un destino mal puesto
    // mandaría la lista a todos los seguidores.
    if (outFile is null && !TelegramSettings.IsPrivateChat(chatId))
    {
        Console.Error.WriteLine("TELEGRAM_OWNER_CHAT_ID tiene que ser el número de un chat personal, no un canal ni un grupo");
        Environment.ExitCode = 1;
        return;
    }

    var watchServices = new ServiceCollection();
    watchServices.AddHttpClient("instagram-graph", c => c.Timeout = TimeSpan.FromSeconds(30));
    watchServices.AddHttpClient("telegram", c => c.Timeout = TimeSpan.FromSeconds(30));
    await using var watchSp = watchServices.BuildServiceProvider();
    var watchHttp = watchSp.GetRequiredService<IHttpClientFactory>();

    var watchNow = DateTimeOffset.UtcNow;
    var own = CompetitorWatchService.ParseUsernames(cfg["Competitors:OwnAccount"]).FirstOrDefault();
    var watcher = new CompetitorWatchService(watchHttp, igSet);
    var rows = new List<CompetitorReport.Row>();
    var failed = new List<(string Username, string Error)>();
    foreach (var username in rivals.Prepend(own).OfType<string>().Distinct())
    {
        var (account, error) = await watcher.FetchAsync(username, CompetitorReport.Since(watchNow));
        if (account is null) failed.Add((username, error!));
        else rows.Add(CompetitorReport.Analyze(account, watchNow));
    }

    Console.WriteLine($"Competidores: {rows.Count} cuentas leídas, {failed.Count} con error");
    if (rows.Count == 0)
    {
        Console.Error.WriteLine($"No se pudo leer ninguna: {string.Join(", ", failed.Select(f => f.Error).Distinct())}");
        Environment.ExitCode = 1;
        return;
    }

    // Seguidores del informe anterior. Redis es opcional: sin él sale sin la diferencia.
    const string followersKey = "ig:competitors:followers";
    ICacheService? cache = null;
    if (cfg["REDIS_URL"] is { Length: > 0 } redisUrl)
    {
        try
        {
            var redisOpts = StackExchange.Redis.ConfigurationOptions.Parse(redisUrl);
            redisOpts.AbortOnConnectFail = false;
            cache = new RedisCacheService(
                await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(redisOpts),
                new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<RedisCacheService>.Instance);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"::warning::Sin Redis, el informe sale sin la diferencia de seguidores ({ex.GetType().Name})");
        }
    }

    var previous = cache is null ? null : await cache.GetAsync<CompetitorReport.FollowerSnapshot>(followersKey);
    var report = CompetitorReport.Build(rows, previous?.Followers ?? [], failed, own, watchNow);

    if (outFile is not null)
    {
        await File.WriteAllTextAsync(outFile, report);
        Console.WriteLine("Informe escrito en el archivo");
        return;
    }

    using var telegramLogs = LoggerFactory.Create(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning));
    var telegram = new TelegramBotClient(watchHttp,
        new TelegramSettings { BotToken = cfg["Telegram:BotToken"] ?? "", ChannelId = chatId! },
        telegramLogs.CreateLogger<TelegramBotClient>());
    if (await telegram.SendEpisodeAsync(report, photoUrl: null) is null)
    {
        Console.Error.WriteLine("Telegram no aceptó el informe. ¿Le escribiste /start al bot desde ese chat?");
        Environment.ExitCode = 1;
        return;
    }

    if (cache is not null && (previous is null || previous.IsStale(watchNow)))
        await cache.SetAsync(followersKey,
            new CompetitorReport.FollowerSnapshot(watchNow, rows.ToDictionary(r => r.Account.Username, r => r.Account.Followers)),
            TimeSpan.FromDays(60));
    Console.WriteLine("Informe enviado");
    return;
}

if (args.Contains("--token-scopes"))
{
    var igTok = new AnimeIndex.Scraper.Infrastructure.Instagram.InstagramSettings();
    new ConfigurationBuilder().AddEnvironmentVariables().Build().GetSection("Instagram").Bind(igTok);

    if (string.IsNullOrWhiteSpace(igTok.AccessToken))
    {
        Console.Error.WriteLine("Falta Instagram__AccessToken");
        Environment.ExitCode = 1;
        return;
    }

    using var httpTok = new HttpClient();
    var dbgUrl = "https://graph.facebook.com/debug_token"
               + $"?input_token={Uri.EscapeDataString(igTok.AccessToken)}"
               + $"&access_token={Uri.EscapeDataString(igTok.AccessToken)}";

    // GetStringAsync a secas tira HttpRequestException en cualquier no-2xx, así
    // que un token vencido salía como un stack trace de .NET y exit code 134 en
    // vez de "el token expiró" — que es JUSTO lo que este comando existe para
    // decir. Pasó en el run 34427821963.
    using var dbgResp = await httpTok.GetAsync(dbgUrl);
    var dbgBody = await dbgResp.Content.ReadAsStringAsync();

    if (!dbgResp.IsSuccessStatusCode)
    {
        var expired = dbgBody.Contains("expired", StringComparison.OrdinalIgnoreCase)
                   || dbgBody.Contains("Session has expired", StringComparison.OrdinalIgnoreCase)
                   || dbgBody.Contains("\"code\":190", StringComparison.Ordinal);
        Console.Error.WriteLine(expired
            ? "El token de Instagram EXPIRÓ o fue invalidado. Generá uno nuevo y actualizá "
              + "INSTAGRAM_ACCESS_TOKEN. Tip: los tokens del Graph API Explorer duran ~1-2 h; "
              + "para los crons hay que cambiarlo por uno largo con fb_exchange_token (60 días)."
            : $"debug_token devolvió {(int)dbgResp.StatusCode}: {dbgBody}");
        Environment.ExitCode = 1;
        return;
    }

    using var dbgDoc = System.Text.Json.JsonDocument.Parse(dbgBody);
    if (!dbgDoc.RootElement.TryGetProperty("data", out var dbgData))
    {
        Console.Error.WriteLine($"Respuesta inesperada de debug_token: {dbgBody}");
        Environment.ExitCode = 1;
        return;
    }

    // Un token corto no sirve para un cron: avisar ANTES de que expire callado.
    if (dbgData.TryGetProperty("expires_at", out var expSoon) && expSoon.GetInt64() > 0)
    {
        var hoursLeft = (expSoon.GetInt64() - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) / 3600.0;
        if (hoursLeft < 24)
            Console.WriteLine(
                $"AVISO: a este token le quedan {hoursLeft:F1} h. Es de corta duración "
                + "(típico del Graph API Explorer). Convertilo a uno de 60 días con "
                + "grant_type=fb_exchange_token antes de dejarlo en un secret.");
    }

    var scopes = dbgData.TryGetProperty("scopes", out var sc) && sc.ValueKind == System.Text.Json.JsonValueKind.Array
        ? sc.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
        : [];

    Console.WriteLine($"App ID   : {(dbgData.TryGetProperty("app_id", out var ai) ? ai.GetString() : "?")}");
    Console.WriteLine($"Tipo     : {(dbgData.TryGetProperty("type", out var ty) ? ty.GetString() : "?")}");
    Console.WriteLine($"Válido   : {(dbgData.TryGetProperty("is_valid", out var iv) && iv.GetBoolean())}");
    if (dbgData.TryGetProperty("expires_at", out var ea) && ea.GetInt64() > 0)
    {
        var days = (ea.GetInt64() - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) / 86400.0;
        Console.WriteLine($"Expira   : en {days:F0} días");
    }
    else Console.WriteLine("Expira   : nunca (token de System User)");

    Console.WriteLine($"Scopes   : {(scopes.Count > 0 ? string.Join(", ", scopes) : "(ninguno reportado)")}");
    Console.WriteLine();

    // El punto del comando.
    var hasInsights = scopes.Any(x =>
        x.Equals("instagram_manage_insights", StringComparison.OrdinalIgnoreCase)
        || x.Equals("instagram_business_manage_insights", StringComparison.OrdinalIgnoreCase));

    if (hasInsights)
    {
        Console.WriteLine("OK: el token PUEDE leer insights. Ya se puede correr --insights.");
    }
    else
    {
        Console.WriteLine("FALTA el permiso de insights (instagram_manage_insights).");
        Console.WriteLine("Agregarlo en el dashboard NO alcanza: hay que REGENERAR el token,");
        Console.WriteLine("porque los tokens ya emitidos no heredan permisos nuevos.");
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Contains("--insights"))
{
    var idx = Array.IndexOf(args, "--insights");
    var days = args.Length > idx + 1 && int.TryParse(args[idx + 1], out var d) ? d : 90;
    var outPath = args.Length > idx + 2 ? args[idx + 2] : "instagram-insights.csv";

    var igIns = new AnimeIndex.Scraper.Infrastructure.Instagram.InstagramSettings();
    new ConfigurationBuilder().AddEnvironmentVariables().Build().GetSection("Instagram").Bind(igIns);

    if (string.IsNullOrWhiteSpace(igIns.AccessToken) || string.IsNullOrWhiteSpace(igIns.IgUserId))
    {
        Console.Error.WriteLine("Faltan Instagram__AccessToken / Instagram__IgUserId");
        Environment.ExitCode = 1;
        return;
    }

    await using var spIns = new ServiceCollection()
        .AddLogging(b => b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; }))
        .AddHttpClient()
        .AddSingleton(igIns)
        .AddSingleton<AnimeIndex.Scraper.Infrastructure.Instagram.InstagramInsightsService>()
        .BuildServiceProvider();

    var insights = spIns.GetRequiredService<AnimeIndex.Scraper.Infrastructure.Instagram.InstagramInsightsService>();
    try
    {
        var since = DateTimeOffset.UtcNow.AddDays(-days);
        var rows = await insights.ExportAsync(since);
        if (rows.Count == 0)
        {
            Console.WriteLine($"No hay piezas publicadas en los ultimos {days} dias.");
            return;
        }

        // UTF-8 CON BOM a propósito: los captions traen emojis y acentos, y Excel
        // abre un CSV sin BOM en la codificación local — los títulos en español
        // salen con símbolos raros. El BOM se lo dice explícitamente.
        await File.WriteAllTextAsync(outPath,
            AnimeIndex.Scraper.Infrastructure.Instagram.InstagramInsightsService.ToCsv(rows),
            new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        // Segundo CSV: métricas de CUENTA por día. Es la única forma de medir si
        // los reels traen seguidores — Meta no expone `follows` por pieza para
        // reels (ver ExportAccountDailyAsync).
        try
        {
            var daily = await insights.ExportAccountDailyAsync(DateTimeOffset.UtcNow.AddDays(-days));
            if (daily.Count > 0)
            {
                var dailyPath = Path.Combine(
                    Path.GetDirectoryName(outPath) ?? ".",
                    Path.GetFileNameWithoutExtension(outPath) + "-cuenta-diario.csv");
                await File.WriteAllTextAsync(dailyPath,
                    AnimeIndex.Scraper.Infrastructure.Instagram.InstagramInsightsService.AccountCsv(daily),
                    new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                Console.WriteLine($"OK -> {dailyPath} ({daily.Count} días)");
            }
        }
        catch (Exception ex)
        {
            // Best effort: el CSV por pieza ya está escrito y es lo principal.
            Console.Error.WriteLine($"AVISO: no se pudieron traer las métricas de cuenta: {ex.Message}");
        }

        var reels = rows.Count(r => r.ProductType.Equals("REELS", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine($"OK -> {outPath}");
        Console.WriteLine($"   {rows.Count} piezas ({reels} reels, {rows.Count - reels} feed) de los ultimos {days} dias");
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"ERROR: {ex.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Contains("--test-imagehost"))
{
    var igTest = new AnimeIndex.Scraper.Infrastructure.Instagram.InstagramSettings();
    new ConfigurationBuilder().AddEnvironmentVariables().Build().GetSection("Instagram").Bind(igTest);

    await using var sp = new ServiceCollection()
        .AddLogging(b => b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; }))
        .AddHttpClient()
        .AddSingleton(igTest)
        .AddSingleton<AnimeIndex.Scraper.Infrastructure.Instagram.MetaGraphApiClient>()
        .BuildServiceProvider();

    var host = igTest.CloudinaryConfigured ? "Cloudinary" : igTest.ImgBbConfigured ? "imgbb" : "NONE (set creds)";
    Console.WriteLine($"Image host in use: {host}");

    // Minimal valid 1×1 PNG.
    var png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
    var api = sp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.Instagram.MetaGraphApiClient>();
    var url = await api.UploadImageAsync(png, $"test-imagehost-{DateTime.UtcNow:yyyyMMddHHmmss}.png");
    Console.WriteLine($"✅ Upload OK → {url}");
    return;
}

// ── Subir música propia para los Reels (Cloudinary, sin DB/Hangfire) ──
// Usage: Instagram__CloudinaryCloudName=... Instagram__CloudinaryApiKey=... \
//        Instagram__CloudinaryApiSecret=... dotnet run --project scraper/AnimeIndex.Scraper -- --upload-music ./musica
// Los archivos deben llamarse {mood}-{n}.mp3 (epic-1.mp3, dark-2.mp3, chill-lofi.mp3…).
// Moods: epic | dark | upbeat | chill | emotional. El publisher los usa
// automáticamente en la próxima corrida (prioridad sobre la biblioteca CC).
if (args.Contains("--upload-music"))
{
    var folderArg = args.SkipWhile(a => a != "--upload-music").Skip(1).FirstOrDefault();
    if (folderArg is null || !Directory.Exists(folderArg))
    {
        Console.WriteLine("❌ Uso: --upload-music <carpeta con {mood}-{n}.mp3>");
        return;
    }

    var igMusic = new AnimeIndex.Scraper.Infrastructure.Instagram.InstagramSettings();
    new ConfigurationBuilder().AddEnvironmentVariables().Build().GetSection("Instagram").Bind(igMusic);

    await using var musicSp = new ServiceCollection()
        .AddLogging(b => b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; }))
        .AddHttpClient()
        .AddSingleton(igMusic)
        .AddSingleton(new AnimeIndex.Scraper.Infrastructure.AiRewrite.AiSettings())
        .AddSingleton<AnimeIndex.Scraper.Infrastructure.AiRewrite.GeminiClient>()
        .AddSingleton<AnimeIndex.Scraper.Infrastructure.Instagram.SunoMusicGenerator>()
        .AddSingleton<AnimeIndex.Scraper.Infrastructure.Instagram.ReelMusicService>()
        .BuildServiceProvider();

    var musicSvc = musicSp.GetRequiredService<AnimeIndex.Scraper.Infrastructure.Instagram.ReelMusicService>();
    var audioFiles = Directory.EnumerateFiles(folderArg)
        .Where(f => new[] { ".mp3", ".m4a", ".wav", ".ogg" }.Contains(Path.GetExtension(f).ToLowerInvariant()))
        .OrderBy(f => f)
        .ToList();
    Console.WriteLine($"Subiendo {audioFiles.Count} track(s) a Cloudinary → {musicSvc.MusicFolder}/ …");

    var ok = 0;
    foreach (var file in audioFiles)
    {
        try
        {
            var trackUrl = await musicSvc.UploadTrackAsync(file);
            Console.WriteLine($"  ✅ {Path.GetFileName(file)} → {trackUrl}");
            ok++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  ❌ {Path.GetFileName(file)}: {ex.Message}");
        }
    }
    Console.WriteLine($"Listo: {ok}/{audioFiles.Count}. El próximo Reel ya usa esta biblioteca.");
    return;
}

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(new JsonFormatter())
    .CreateBootstrapLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);

    // ─── Production env var validation (fail fast) ───────
    if (builder.Environment.IsProduction())
    {
        if (string.IsNullOrEmpty(builder.Configuration["DATABASE_URL"])
            && string.IsNullOrEmpty(builder.Configuration.GetConnectionString("DefaultConnection")))
            throw new InvalidOperationException("Missing required environment variable: DATABASE_URL");
    }

    // ─── Serilog ──────────────────────────────────────────
    builder.Services.AddSerilog((services, lc) => lc
        .ReadFrom.Configuration(builder.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .Enrich.WithProperty("Service", "scraper")
        .WriteTo.Console(new JsonFormatter()));

    // ─── Database ─────────────────────────────────────────
    var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
    if (string.IsNullOrEmpty(connectionString))
        connectionString = builder.Configuration["DATABASE_URL"];
    if (string.IsNullOrEmpty(connectionString))
        throw new InvalidOperationException("No database connection string configured.");

    // Convert postgresql:// URI to ADO.NET format (Railway/Supabase use URI format)
    connectionString = NormalizePostgresConnectionString(connectionString);

    builder.Services.AddDbContext<AppDbContext>(options =>
        options.UseNpgsql(connectionString, npgsqlOptions =>
        {
            npgsqlOptions.EnableRetryOnFailure(
                maxRetryCount: 3,
                maxRetryDelay: TimeSpan.FromSeconds(5),
                errorCodesToAdd: null);
            npgsqlOptions.CommandTimeout(60); // scraper upserts can be slower
        }));

    // ─── Hangfire (shared PostgreSQL with API) ────────────
    builder.Services.AddHangfire(config => config
        .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
        .UseSimpleAssemblyNameTypeSerializer()
        .UseRecommendedSerializerSettings()
        .UsePostgreSqlStorage(opts =>
        {
            opts.UseNpgsqlConnection(connectionString);
        },
        new Hangfire.PostgreSql.PostgreSqlStorageOptions
        {
            // GHA runs up to 6 hours. Prevent a second Hangfire worker from
            // re-queuing the same job after the default 30-min window.
            InvisibilityTimeout = TimeSpan.FromHours(7),
        }));

    builder.Services.AddHangfireServer((BackgroundJobServerOptions options) =>
    {
        options.WorkerCount = 1; // single worker — scrape jobs are long (hours)
        options.Queues = ["scraper", "default"];
    });

    // ─── Instagram settings ────────────────────────────────
    var igSettings = new AnimeIndex.Scraper.Infrastructure.Instagram.InstagramSettings();
    builder.Configuration.GetSection("Instagram").Bind(igSettings);
    builder.Services.AddSingleton(igSettings);

    // ─── Anime news settings ───────────────────────────────
    var animeNewsSettings = new AnimeIndex.Scraper.Infrastructure.AnimeNewsSettings();
    builder.Configuration.GetSection("AnimeNews").Bind(animeNewsSettings);
    builder.Services.AddSingleton(animeNewsSettings);

    // ─── AI rewrite settings (Gemini, optional) ────────────
    var aiSettings = new AnimeIndex.Scraper.Infrastructure.AiRewrite.AiSettings();
    builder.Configuration.GetSection("Ai").Bind(aiSettings);
    builder.Services.AddSingleton(aiSettings);

    // ─── Discord settings ──────────────────────────────────
    var discordSettings = new DiscordSettings();
    builder.Configuration.GetSection("Discord").Bind(discordSettings);
    builder.Services.AddSingleton(discordSettings);

    // ─── Telegram settings ─────────────────────────────────
    var telegramSettings = new TelegramSettings();
    builder.Configuration.GetSection("Telegram").Bind(telegramSettings);
    builder.Services.AddSingleton(telegramSettings);

    var webPushSettings = new AnimeIndex.Scraper.Infrastructure.Notifications.WebPushSettings();
    builder.Configuration.GetSection("WebPush").Bind(webPushSettings);
    builder.Services.AddSingleton(webPushSettings);

    // ─── HTTP clients ─────────────────────────────────────
    builder.Services.AddHttpClient("discord", c =>
    {
        c.Timeout = TimeSpan.FromSeconds(15);
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SheicobAnime-Scraper/1.0");
    });
    builder.Services.AddHttpClient("telegram", c =>
    {
        c.Timeout = TimeSpan.FromSeconds(30);
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SheicobAnime-Scraper/1.0");
    });
    builder.Services.AddHttpClient("instagram-graph", c =>
    {
        c.Timeout = TimeSpan.FromSeconds(30);
    });
    builder.Services.AddHttpClient("probe", c =>
    {
        c.Timeout = TimeSpan.FromSeconds(10);
    });
    builder.Services.AddHttpClient("resend", c =>
    {
        c.BaseAddress = new Uri("https://api.resend.com");
        c.Timeout = TimeSpan.FromSeconds(15);
    });
    builder.Services.AddHttpClient("resolver", c =>
    {
        c.Timeout = TimeSpan.FromSeconds(30);
        c.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
    });
    // SeekStreaming API calls (api-token header added in SeekStreamingClient constructor)
    builder.Services.AddHttpClient("seekstreaming", c =>
    {
        c.BaseAddress = new Uri("https://seekstreaming.com");
        c.Timeout = TimeSpan.FromSeconds(30);
    });
    // Large-file download client for tus upload pipeline (streams source MP4)
    builder.Services.AddHttpClient("seek-download", c =>
    {
        c.Timeout = TimeSpan.FromMinutes(90);
        c.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
    });
    // tus PATCH client — no base URL, generous timeout for large uploads
    builder.Services.AddHttpClient("seek-tus", c =>
    {
        c.Timeout = TimeSpan.FromMinutes(90);
    });
    // Multi-host upload client (DoodStream / Voe) — local upload: el POST sube el
    // archivo entero, así que necesita timeout largo (igual que las subidas a Seek).
    builder.Services.AddHttpClient("multihost", c =>
    {
        c.Timeout = TimeSpan.FromMinutes(90);
    });
    // RSS feed fetcher — reads anime news XML feeds
    builder.Services.AddHttpClient("news-rss", c =>
    {
        c.Timeout = TimeSpan.FromSeconds(20);
        c.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (compatible; SheicobAnime-NewsBot/1.0; +https://sheicobanime.sheicob.workers.dev)");
    });
    // Gemini (AI rewrite) — free-tier generateContent endpoint
    builder.Services.AddHttpClient("gemini", c => c.Timeout = TimeSpan.FromSeconds(60));

    // ─── Discord publishing services ───────────────────────
    builder.Services.AddScoped<DiscordWebhookClient>();
    builder.Services.AddScoped<DiscordPublisherService>();

    // ─── Telegram publishing services ──────────────────────
    builder.Services.AddScoped<TelegramBotClient>();
    builder.Services.AddScoped<TelegramPublisherService>();

    builder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Notifications.WebPushPublisherService>();

    // Revalidación on-demand del frontend (purga el cache KV al terminar el scrape)
    builder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.SiteRevalidationService>();

    // ─── Instagram publishing services ────────────────────
    builder.Services.AddScoped<MetaGraphApiClient>();
    builder.Services.AddScoped<InstagramImageService>();
    builder.Services.AddScoped<InstagramVideoService>();
    builder.Services.AddScoped<SunoMusicGenerator>();
    builder.Services.AddScoped<ReelMusicService>();
    builder.Services.AddScoped<CaptionGeneratorService>();
    builder.Services.AddScoped<InstagramPublisherService>();

    // ─── Anime news RSS + Instagram news pipeline ─────────
    builder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.OfficialChannelFeedService>();
    builder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.AnimeNewsFeedService>();
    builder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.AiRewrite.GeminiClient>();
    builder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.AiRewrite.NewsRewriteService>();
    builder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.AnimeNewsImageService>();
    builder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.TrailerDownloadService>();
    builder.Services.AddScoped<AnimeIndex.Scraper.Infrastructure.Instagram.AnimeNewsPublisherService>();

    // ─── Scraper services ─────────────────────────────────
    builder.Services.AddScoped<MirrorProbeService>();
    builder.Services.AddScoped<UpsertPipelineService>();
    builder.Services.AddScoped<DeadLetterAlerter>();
    builder.Services.AddScoped<JkAnimeHttpClient>();
    builder.Services.AddScoped<KatanimeHttpClient>();
    builder.Services.AddSingleton<SeekStreamingClient>();
    builder.Services.AddSingleton<TusVideoUploader>();
    builder.Services.AddScoped<MultiHostUploadService>();
    builder.Services.AddScoped<SeekStreamingUploadService>();

    // ─── Hoster resolvers (reuse same impls as API) ───────
    builder.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.VoeResolver>();
    builder.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.Mp4UploadResolver>();
    builder.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.OkruResolver>();
    builder.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.StreamwishResolver>();
    builder.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.VidhideResolver>();
    // Extra resolvers that katanime commonly exposes and that aren't IP-bound — high-value for the fallback.
    builder.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.MediafireResolver>();
    builder.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.MixdropResolver>();
    // Streamtape: MP4 directo y cloud-friendly — alto valor como fuente de upload.
    builder.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.IHosterResolver, AnimeIndex.Api.Infrastructure.Resolvers.StreamtapeResolver>();
    builder.Services.AddSingleton<AnimeIndex.Api.Infrastructure.Resolvers.ResolverRegistry>();

    // ─── Scrape strategies (all IScrapeStrategy impls) ────
    // Source1 (AnimeFlv) removed — consistently blocked by Cloudflare, 0 data indexed.
    // Note: Playwright removed — all scraping now uses pure HTTP (10-50x faster).
    builder.Services.AddScoped<IScrapeStrategy, Source2Strategy>();
    // Source3 (animeav1): reemplazo de jkanime desde oct-2026 (su Cloudflare bloquea
    // los runners). Cuál corre lo decide Scraper:AutoSources — ver ScrapeSchedulerJob.
    builder.Services.AddHttpClient("animeav1", c =>
    {
        c.Timeout = TimeSpan.FromSeconds(30);
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        c.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "es-419,es;q=0.9,en;q=0.5");
    });
    builder.Services.AddScoped<AnimeAv1Importer>();
    builder.Services.AddScoped<IScrapeStrategy, Source3Strategy>();

    // ─── Hangfire job classes ─────────────────────────────
    builder.Services.AddScoped<ScrapeOrchestratorJob>();
    builder.Services.AddScoped<ScrapeSchedulerJob>();
    builder.Services.AddScoped<BackfillJob>();
    builder.Services.AddScoped<WatchProgressCleanupJob>();
    builder.Services.AddScoped<MirrorHealthCheckJob>();
    builder.Services.AddScoped<AnimeNewsJob>();

    var app = builder.Build();

    // ─── Register recurring jobs ──────────────────────────
    using (var scope = app.Services.CreateScope())
    {
        var recurring = scope.ServiceProvider.GetRequiredService<IRecurringJobManager>();

        // Single scheduler — runs daily at 02:00 UTC (23:00 Argentina)
        var scraperCron = builder.Configuration["Hangfire:SchedulerCron"] ?? "0 2 * * *";
        recurring.AddOrUpdate<ScrapeSchedulerJob>(
            "scrape-scheduler",
            "scraper",
            job => job.RunAsync(CancellationToken.None),
            scraperCron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

        // Remove legacy source1 scheduler if it exists
        recurring.RemoveIfExists("scrape-scheduler-source2");

        // Daily cleanup of anonymous watch_progress rows (180-day retention)
        recurring.AddOrUpdate<WatchProgressCleanupJob>(
            "watch-progress-cleanup",
            "scraper",
            job => job.RunAsync(CancellationToken.None),
            "0 3 * * *", // 03:00 UTC daily
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

        // Daily mirror health check — probes 500 oldest-checked mirrors
        recurring.AddOrUpdate<MirrorHealthCheckJob>(
            "mirror-health-check",
            "scraper",
            job => job.RunAsync(CancellationToken.None),
            "0 4 * * *", // 04:00 UTC daily
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

        // Anime news RSS → Instagram: each hour from 11:00–23:00 UTC = 8 AM–8 PM Argentina (UTC-3).
        // No posts during madrugada. MaxPerRun=1 → at most 1 post/run.
        // Override via Hangfire:NewsJobCron to adjust the window.
        // Examples:
        //   "0 11-23 * * *"   → 8 AM–8 PM Argentina (default)
        //   "0 12-22 * * *"   → 9 AM–7 PM Argentina (narrower)
        //   "0 11-23,0,1 * * *" → extend to midnight + 1 AM Argentina
        var newsCron = builder.Configuration["Hangfire:NewsJobCron"] ?? "0 11-23 * * *";
        recurring.AddOrUpdate<AnimeNewsJob>(
            "anime-news",
            "scraper",
            job => job.RunAsync(CancellationToken.None),
            newsCron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

        // Apply any pending EF Core migrations (safety net if deploy workflow skipped them)
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();

        // Auto-create initial scrape jobs if none exist (first deployment bootstrap)
        var autoSources = ScrapeSchedulerJob.GetAutoSources(builder.Configuration);
        var autoJobTypes = autoSources.Select(s => "scrape:" + s).ToList();
        var hasJobs = await db.ScrapeJobs.AnyAsync(j =>
            (j.Status == "pending" || j.Status == "running") && autoJobTypes.Contains(j.JobType));
        if (!hasJobs && autoSources.Length > 0)
        {
            Log.Information("No pending/running scrape jobs found — creating initial job for {Source}", autoSources[0]);
            db.ScrapeJobs.Add(new AnimeIndex.Api.Data.Entities.ScrapeJob
            {
                JobType = "scrape:" + autoSources[0],
                Status = "pending",
                ScheduledAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Trigger scheduler immediately on startup to process any pending jobs
        // (instead of waiting for the next cron tick)
        var jobClient = scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>();
        jobClient.Enqueue<ScrapeSchedulerJob>(j => j.RunAsync(CancellationToken.None));
        Log.Information("Enqueued immediate ScrapeSchedulerJob run on startup");
    }

    await app.RunAsync();
}
catch (HostAbortedException)
{
    // Expected when EF Core design-time tools build the host then abort it.
}
catch (Exception ex)
{
    Log.Fatal(ex, "Scraper worker terminated unexpectedly");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync();
}

/// <summary>
/// Converts a postgresql:// URI to ADO.NET connection string format.
/// Hangfire.PostgreSql does not support URI format natively.
/// </summary>
static string NormalizePostgresConnectionString(string input)
{
    if (!input.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase)
        && !input.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase))
        return input;

    var uri = new Uri(input);
    var userInfo = uri.UserInfo.Split(':', 2);
    var user = Uri.UnescapeDataString(userInfo[0]);
    var pass = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "";
    var host = uri.Host;
    var port = uri.Port > 0 ? uri.Port : 5432;
    var database = uri.AbsolutePath.TrimStart('/');

    return $"Host={host};Port={port};Database={database};Username={user};Password={pass};SSL Mode=Require;Trust Server Certificate=true;Maximum Pool Size=3";
}
