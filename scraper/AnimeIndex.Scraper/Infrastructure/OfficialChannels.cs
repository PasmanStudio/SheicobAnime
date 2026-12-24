using System.Globalization;
using System.Text.RegularExpressions;

namespace AnimeIndex.Scraper.Infrastructure;

/// <summary>Un video publicado por el canal oficial de un estudio o distribuidora.</summary>
public sealed record OfficialUpload(string VideoId, string Title, double DurationSeconds, DateTime PublishedAt)
{
    public string Url => $"https://www.youtube.com/watch?v={VideoId}";

    /// <summary>Miniatura que YouTube genera siempre (480×360).</summary>
    public string ThumbnailUrl => $"https://i.ytimg.com/vi/{VideoId}/hqdefault.jpg";

    /// <summary>La grande (1280×720), que no existe para todos los videos.</summary>
    public static string LargeThumbnail(string url) => url.Replace("/hqdefault.jpg", "/maxresdefault.jpg");
}

/// <summary>
/// Canales oficiales japoneses de YouTube: los tráilers salen ahí antes que en
/// cualquier medio en español. Medido en dic-2026, nuestro reel salía ~10 h
/// después del PV (mediana, n=7).
///
/// Los canales suben sobre todo clips, avances de episodio, radios y
/// comerciales; <see cref="IsAnnouncement"/> deja pasar solo lo que es noticia.
/// </summary>
public static partial class OfficialChannels
{
    public const string SourcePrefix = "yt-";

    // Un tráiler, no un avance de 15 s ni un especial. 360 es también el tope
    // de TrailerDownloadService.EvaluateEmbeddedByProvenance.
    private const double MinSeconds = 10;
    private const double MaxSeconds = 360;

    public static bool IsOfficialSource(string? sourceKey) =>
        sourceKey?.StartsWith(SourcePrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// Una línea "id|~|timestamp|~|duración|~|título" del listado de yt-dlp.
    /// Null si no sirve como noticia: estreno todavía no emitido (sin fecha ni
    /// duración), largo fuera de rango o título que no anuncia nada.
    /// </summary>
    public static OfficialUpload? ParseLine(string line, string separator)
    {
        var parts = line.Split(separator, 4);
        if (parts.Length < 4) return null;
        if (!VideoIdRegex().IsMatch(parts[0])) return null;
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch)) return null;
        if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)) return null;
        if (seconds is < MinSeconds or > MaxSeconds) return null;

        var title = parts[3].Trim();
        return IsAnnouncement(title)
            ? new OfficialUpload(parts[0], title, seconds, DateTimeOffset.FromUnixTimeSeconds((long)epoch).UtcDateTime)
            : null;
    }

    /// <summary>
    /// ¿El título anuncia algo (PV, teaser, tráiler, temporada confirmada, video
    /// musical, opening o ending)? Exige una palabra de anuncio y ninguna de las
    /// de relleno: es mejor perderse un anuncio que publicar un avance de episodio.
    /// </summary>
    public static bool IsAnnouncement(string title) =>
        AnnouncementRegex().IsMatch(title) && !FillerRegex().IsMatch(title);

    /// <summary>¿Tiene kana o kanji? Un texto así no se publica en una cuenta en español.</summary>
    public static bool HasJapanese(string? text) => text is not null && JapaneseRegex().IsMatch(text);

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoIdRegex();

    // Las siglas latinas van con frontera propia: los títulos las pegan a kanji
    // ("ティザーPV②", "メインPV第2弾") y ahí \b no corta. Van los dos idiomas porque
    // YouTube devuelve el título en inglés cuando el canal lo tradujo.
    [GeneratedRegex(
        @"(?<![A-Za-z])(?:PV|MV|trailer|teaser|music video|announcement|opening video|ending video|creditless)(?![A-Za-z])|" +
        @"本予告|特報|予告編|予告映像|ティザー|トレーラー|ミュージックビデオ|ノンクレジット|ノンテロップ|" +
        @"制作決定|製作決定|放送決定|公開決定|配信決定|アニメ化",
        RegexOptions.IgnoreCase)]
    private static partial Regex AnnouncementRegex();

    // Avances de episodio, radios, charlas, comerciales, stands, making-of,
    // tomos de manga, videojuegos y copias subtituladas del mismo tráiler.
    [GeneratedRegex(
        @"第\s*[0-9０-９一二三四五六七八九十]+\s*[話回]|次回予告|WEB予告|[0-9０-９]+\s*巻|" +
        @"(?<![A-Za-z])(?:preview|episode|ep\.?\s?\d+|CM|interview|making|live clip|radio|podcast|eng sub|gameplay|nintendo|booth)(?![A-Za-z])|" +
        @"ラジオ|切り抜き|生配信|生放送|特番|トーク|メイキング|コメンタリー|インタビュー|コメント|座談会|聖地巡礼|" +
        @"ブース|グッズ|商品|Blu-?ray|DVD|発売|コミカライズ|ゲーム|ダイジェスト|ハイライト|ミニアニメ|カバー",
        RegexOptions.IgnoreCase)]
    private static partial Regex FillerRegex();

    [GeneratedRegex(@"[\u3040-\u30FF\u3400-\u4DBF\u4E00-\u9FFF]")]
    private static partial Regex JapaneseRegex();
}
