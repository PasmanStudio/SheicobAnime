using AnimeIndex.Api.Data;
using AnimeIndex.Api.Data.Entities;
using AnimeIndex.Scraper.Infrastructure.Instagram;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure;

/// <summary>
/// Guarda en anime_news_items los anuncios nuevos de los canales oficiales
/// japoneses. Desde ahí compiten con las notas de los medios en español.
///
/// No usa el RSS de YouTube: medido el 23-dic-2026 desde los runners, respondió
/// 503 en ~3 de cada 4 pedidos. El listado de yt-dlp anduvo 40 de 40 en ~1 s.
/// </summary>
public class OfficialChannelFeedService(
    AppDbContext db,
    TrailerDownloadService trailers,
    AnimeNewsSettings settings,
    ILogger<OfficialChannelFeedService> logger)
{
    private const int ParallelChannels = 4;

    /// <summary>Best-effort: si YouTube no responde, la corrida sigue con las notas de siempre.</summary>
    public async Task<int> FetchAndInsertAsync(CancellationToken ct = default)
    {
        if (settings.OfficialChannels.Count == 0) return 0;
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-settings.MaxAgeHours);
            var found = new System.Collections.Concurrent.ConcurrentBag<(string Source, OfficialUpload Upload)>();
            var failed = new System.Collections.Concurrent.ConcurrentBag<string>();

            await Parallel.ForEachAsync(settings.OfficialChannels,
                new ParallelOptions { MaxDegreeOfParallelism = ParallelChannels, CancellationToken = ct },
                async (channel, token) =>
                {
                    var uploads = await trailers.ListChannelAsync(channel.ChannelId, token);
                    if (uploads is null) { failed.Add(channel.Key); return; }
                    foreach (var u in uploads.Where(u => u.PublishedAt >= cutoff))
                        found.Add((OfficialChannels.SourcePrefix + channel.Key, u));
                });

            if (!failed.IsEmpty)
                logger.LogWarning("Canales oficiales: no se pudieron leer {Failed} de {Total}: {Keys}",
                    failed.Count, settings.OfficialChannels.Count, string.Join(", ", failed.Order()));

            // Por video y no por canal: dos socios del comité suben el mismo.
            var fresh = found.DistinctBy(f => f.Upload.VideoId).ToList();
            var ids = fresh.Select(f => f.Upload.VideoId).ToList();
            var known = (await db.AnimeNewsItems
                    .Where(n => n.SourceKey.StartsWith(OfficialChannels.SourcePrefix) && ids.Contains(n.RssGuid))
                    .Select(n => n.RssGuid)
                    .ToListAsync(ct))
                .ToHashSet();
            fresh.RemoveAll(f => known.Contains(f.Upload.VideoId));

            db.AnimeNewsItems.AddRange(fresh.Select(f => new AnimeNewsItem
            {
                SourceKey    = f.Source,
                RssGuid      = f.Upload.VideoId,
                Title        = f.Upload.Title,
                ImageUrl     = f.Upload.ThumbnailUrl,
                ArticleUrl   = f.Upload.Url,
                PublishedAt  = f.Upload.PublishedAt,
                FetchedAt    = DateTime.UtcNow,
                IgPostStatus = "pending",
            }));
            await db.SaveChangesAsync(ct);

            logger.LogInformation("Canales oficiales: {New} anuncio(s) nuevo(s){Titles}", fresh.Count,
                fresh.Count == 0 ? "" : " → " + string.Join(" ∥ ", fresh.Select(f => $"[{f.Source}] {f.Upload.Title}")));
            return fresh.Count;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            logger.LogWarning(ex, "Canales oficiales: falló la lectura — la corrida sigue sin ellos");
            return 0;
        }
    }
}
