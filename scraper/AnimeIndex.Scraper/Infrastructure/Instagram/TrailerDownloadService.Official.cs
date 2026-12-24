using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.Instagram;

/// <summary>
/// Un video de canal oficial ya consultado. <paramref name="Readable"/> en false
/// = YouTube no lo mostró (estreno sin emitir, bloqueo, región).
/// </summary>
public sealed record OfficialVideo(TrailerCandidate? Candidate, bool Readable, string? Description);

public partial class TrailerDownloadService
{
    private const int ChannelListing = 20;

    /// <summary>
    /// Anuncios recientes de un canal, del más nuevo al más viejo. La pestaña
    /// /videos no trae Shorts ni directos. approximate_date da la hora exacta
    /// dentro de las primeras 24 h, y después solo el día. Null si no se pudo leer.
    /// </summary>
    public async Task<IReadOnlyList<OfficialUpload>?> ListChannelAsync(string channelId, CancellationToken ct = default)
    {
        var url = $"https://www.youtube.com/channel/{channelId}/videos";
        var lines = await RunYtDlpLinesAsync(
            $"--flat-playlist -I 1:{ChannelListing} --extractor-args \"youtubetab:approximate_date\" " +
            $"--print \"%(id)s{FieldSeparator}%(timestamp)s{FieldSeparator}%(duration)s{FieldSeparator}%(title)s\" " +
            CommonArgs(url) +
            $"--no-warnings --socket-timeout 20 \"{url}\"", ct);

        return lines is null or { Length: 0 }
            ? null
            : [.. lines.Select(l => OfficialChannels.ParseLine(l, FieldSeparator)).OfType<OfficialUpload>()];
    }

    /// <summary>Metadata real del video, con la descripción oficial (fecha, plataforma, staff).</summary>
    public async Task<OfficialVideo> ReadOfficialVideoAsync(string videoUrl, CancellationToken ct = default)
    {
        var line = await RunYtDlpPrintAsync(
            $"--skip-download --print \"%(id)s{FieldSeparator}%(duration)s{FieldSeparator}%(title)s{FieldSeparator}%(description)j\" " +
            CommonArgs(videoUrl) +
            $"--no-warnings --socket-timeout 20 \"{videoUrl}\"", ct);
        if (line is null) return new OfficialVideo(null, Readable: false, null);

        var candidate = EvaluateEmbeddedByProvenance(videoUrl, line);
        return new OfficialVideo(candidate, Readable: true, ReadDescription(line));
    }

    /// <summary>El 4º campo es un string JSON: así la descripción entra en una sola línea. Público para tests.</summary>
    public static string? ReadDescription(string printedLine)
    {
        var parts = printedLine.Split(FieldSeparator, 4);
        if (parts.Length < 4) return null;
        try
        {
            var text = JsonSerializer.Deserialize<string>(parts[3])?.Trim();
            return string.IsNullOrEmpty(text) ? null : text.Length > 1500 ? text[..1500] : text;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
