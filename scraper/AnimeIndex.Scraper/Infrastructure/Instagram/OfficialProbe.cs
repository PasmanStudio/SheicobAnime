using AnimeIndex.Api.Data.Entities;
using AnimeIndex.Scraper.Infrastructure.AiRewrite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.Instagram;

/// <summary>
/// Prueba de los canales oficiales sin DB ni Instagram: lee los canales, le pide
/// a la IA que elija (como corrida fija y como express), traduce las primeras N y
/// renderiza la elegida. No publica nada; los MP4 quedan en <c>outDir</c>.
///
/// Usage: dotnet run --project scraper/AnimeIndex.Scraper -- --official-probe [N] [outDir]
/// </summary>
public static class OfficialProbe
{
    public static async Task RunAsync(
        IHttpClientFactory httpFactory, ILoggerFactory loggers, int count, string outDir, CancellationToken ct = default)
    {
        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var settings = new InstagramSettings { FfmpegTimeoutMinutes = 15 };
        config.GetSection("Instagram").Bind(settings);
        var ai = new AiSettings();
        config.GetSection("Ai").Bind(ai);
        var news = new AnimeNewsSettings();

        var trailers = new TrailerDownloadService(settings, loggers.CreateLogger<TrailerDownloadService>());
        var gemini = new GeminiClient(httpFactory, ai, loggers.CreateLogger<GeminiClient>());
        var rewriter = new NewsRewriteService(ai, gemini, loggers.CreateLogger<NewsRewriteService>());
        Directory.CreateDirectory(outDir);

        var items = new List<AnimeNewsItem>();
        foreach (var channel in news.OfficialChannels)
        {
            var uploads = await trailers.ListChannelAsync(channel.ChannelId, ct);
            Console.WriteLine($"CANAL {channel.Key}: {(uploads is null ? "NO SE PUDO LEER" : $"{uploads.Count} anuncio(s)")}");
            foreach (var u in uploads ?? [])
            {
                Console.WriteLine($"   {u.PublishedAt:MM-dd HH:mm} {u.DurationSeconds,4:F0}s {u.Title}");
                items.Add(new AnimeNewsItem
                {
                    Id = Guid.NewGuid(), SourceKey = OfficialChannels.SourcePrefix + channel.Key, RssGuid = u.VideoId,
                    Title = u.Title, ArticleUrl = u.Url, ImageUrl = u.ThumbnailUrl,
                    PublishedAt = u.PublishedAt, FetchedAt = DateTime.UtcNow,
                });
            }
        }
        items = [.. items.OrderByDescending(i => i.PublishedAt).Take(35)];
        if (items.Count == 0) return;

        var ordered = items;
        if (ai.IsConfigured)
        {
            var list = AnimeNewsPublisherService.SelectionList(items);
            Task<string> AskGemini(string system, string user) => gemini.GenerateAsync(system, user, useWebSearch: false, ct);
            async Task<int?> AskAsync(string label, IReadOnlyList<string> published, bool express)
            {
                string answer;
                try
                {
                    answer = await AskGemini(
                        AnimeNewsPublisherService.SelectionPrompt("", AnimeNewsPublisherService.PublishedTitlesPrompt(published), express), list);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // Como en producción: sin la IA se sigue, y el render se prueba igual.
                    Console.WriteLine($"ELECCIÓN {label}: SIN RESPUESTA DE LA IA ({ex.GetType().Name})");
                    return null;
                }
                var (index, _) = AnimeNewsPublisherService.ParseSelection(answer, items.Count);
                var repeated = AnimeNewsPublisherService.ParseIndexList(answer, "repetidas", items.Count);
                Console.WriteLine($"ELECCIÓN {label}: {(index is { } i ? items[i].Title : "ninguna")}");
                var confirmed = await AnimeNewsPublisherService.ConfirmRepeatsAsync(items, repeated, published, AskGemini);
                foreach (var r in repeated)
                    Console.WriteLine($"   {(confirmed.Contains(r) ? "repetida" : "NO confirmada, sigue en carrera")}: {items[r].Title}");
                return index;
            }

            // Casos reales del 23 y 24-dic-2026: solo la 0, la 1 y la 4 son obras ya publicadas.
            string[] titles =
            [
                "My Bias is Obsessed with Me estrenará anime en abril de 2027",
                "Isshiki-san Wants to Know Love muestra fragmento de su ending en un nuevo tráiler",
                "Medalist revela tráiler completo y tema de Tatsuya Kitani",
                "TVアニメ「帰還者の魔法は特別です」第三期制作決定キャストメッセージ",
                "The Demons Are Planning Something Good anuncia su estreno en abril de 2027 con un tráiler",
                "Fall in Love, You False Angels se estrenará en abril de 2027",
                "Otherworldly Munchkin suma dos voces y reajusta su equipo",
            ];
            string[] posted =
            [
                "El webtoon Oshi no Ichizu Sugiru Shuuchaku wo, Watashi wa Mada Shiranai tendrá una adaptación al anime",
                "TVアニメ『一式さんは恋を知りたい。』本PV", "Sakamoto Days estrena tráiler de su temporada 2",
                "JUJUTSU KAISEN estrenará su temporada 4 en octubre de 2027",
                "TVアニメ『魔のものたちは企てる』ティザーPV｜《2027年4月放送開始！》",
                "El live action de The Long Summer of August 31 suma a ocho actores",
            ];
            var known = titles.Select(t => new AnimeNewsItem { SourceKey = "x", RssGuid = t, Title = t, ArticleUrl = "" }).ToList();
            // Varias veces: el fallo del 24-dic fue contestar distinto a lo mismo.
            for (var round = 1; round <= 3; round++)
            {
                var answered = false;
                var same = await AnimeNewsPublisherService.ConfirmRepeatsAsync(
                    known, Enumerable.Range(0, known.Count).ToHashSet(), posted, async (system, user) =>
                    {
                        var answer = await AskGemini(system, user);
                        answered = true;
                        if (round == 1) Console.WriteLine($"   respuesta: {answer.ReplaceLineEndings(" ")}");
                        return answer;
                    });
                Console.WriteLine($"CONTROL DE REPETIDAS {round} (esperado 0,1,4): " +
                                  (answered ? string.Join(',', same.Order()) : "SIN RESPUESTA DE LA IA"));
            }

            var best = await AskAsync("fija", [], express: false);
            await AskAsync("express", [], express: true);
            if (best is { } b)
            {
                await AskAsync("tras publicarla", [items[b].Title], express: false);
                // Caso del 23-dic-2026: con reels publicados de OTRAS obras no se tiene que descartar nada.
                await AskAsync("con otras obras publicadas",
                    ["JUJUTSU KAISEN estrenará su temporada 4 en octubre de 2027", "ONE PIECE FILM GOD VALLEY anuncia su estreno en Japón",
                     "Sakamoto Days estrena tráiler de su temporada 2"], express: false);
                ordered = [items[b], .. items.Where((_, i) => i != b)];
            }
        }

        var video = new InstagramVideoService(settings, loggers.CreateLogger<InstagramVideoService>());
        var images = new AnimeNewsImageService(httpFactory, loggers.CreateLogger<AnimeNewsImageService>(), settings);
        var n = 0;
        foreach (var item in ordered.Take(count))
        {
            n++;
            Console.WriteLine($"── {n:00} {item.Title}  {item.ArticleUrl}");
            try
            {
                var official = await trailers.ReadOfficialVideoAsync(item.ArticleUrl, ct);
                if (official.Candidate is not { } candidate)
                {
                    Console.WriteLine($"   SIN VIDEO (legible: {official.Readable})");
                    continue;
                }
                item.Summary = official.Description;
                Console.WriteLine($"   material: {item.Summary?.Replace("\n", " / ")}");
                var content = await rewriter.RewriteAsync(item, ct);
                Console.WriteLine($"   publicable: {AnimeNewsPublisherService.IsPublishableTranslation(content)} | {content.Hook} | " +
                                  $"{content.Cuando ?? "-"} | {content.Donde ?? "-"}");
                Console.WriteLine($"   {content.Resumen}\n   {content.Headline}\n   {content.Caption.Replace("\n", " / ")}\n   #{string.Join(" #", content.Hashtags)}");
                var clip = await trailers.DownloadAsync(candidate.Url, ct);
                if (clip is null) { Console.WriteLine("   NO BAJÓ"); continue; }
                try
                {
                    Console.WriteLine($"   BAJÓ ({candidate.DurationSeconds:F0}s, {new FileInfo(clip).Length / 1048576.0:F1} MB)");
                    var cards = NewsFacts.CardsFor(content);
                    foreach (var c in cards) Console.WriteLine($"   dato: {c.Etiqueta} | {c.Dato} | {c.Detalle ?? "-"}");
                    if (n > 1) continue; // el render es lo caro: solo la elegida
                    var photos = new List<string> { OfficialUpload.LargeThumbnail(item.ImageUrl!), item.ImageUrl! };
                    var slides = await images.GenerateReelSlidesAsync(item, content, photos, maxKeyPoints: 0, ct: ct);
                    var (hook, overlay) = images.GenerateVideoReelLayers(content);
                    var reel = await video.GenerateTrailerReelAsync(
                        clip, hook, overlay, slides.Skip(1).ToList(), candidate.DurationSeconds, null, ct);
                    var file = Path.Combine(outDir, "official-probe.mp4");
                    await File.WriteAllBytesAsync(file, reel.Mp4, ct);
                    Console.WriteLine($"   RENDERIZÓ {reel.DurationSeconds:F1}s, {reel.Mp4.Length / 1048576.0:F1} MB → {file}");
                    if (images.GenerateFactsReelLayers(content) is { } layers)
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        var facts = await video.GenerateFactsReelAsync(clip, layers, candidate.DurationSeconds, null, ct);
                        await File.WriteAllBytesAsync(Path.Combine(outDir, "official-probe-datos.mp4"), facts.Mp4, ct);
                        Console.WriteLine($"   RENDERIZÓ CON DATOS {facts.DurationSeconds:F1}s, {facts.Mp4.Length / 1048576.0:F1} MB en {watch.Elapsed.TotalSeconds:F0}s");
                    }
                    Console.WriteLine($"   DESCRIPCIÓN:\n{AnimeNewsPublisherService.BuildCaption(content)}");
                }
                finally
                {
                    TrailerDownloadService.CleanUp(clip);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ERROR: {ex.Message}");
            }
        }
    }
}
