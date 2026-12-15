using System.Globalization;
using System.Text;
using AnimeIndex.Scraper.Infrastructure.Instagram;

namespace AnimeIndex.Scraper.Infrastructure.YouTube;

/// <summary>
/// Música de fondo de los videos de YouTube. Usa la biblioteca CC BY de los
/// reels (<see cref="ReelMusicService.Library"/>, Kevin MacLeod): libre para uso
/// comercial con crédito, que va en la descripción. Nunca OSTs ni música
/// comercial (Content ID).
///
/// Mezcla: varios tracks del mismo mood unidos con fundido cruzado, en loop
/// hasta cubrir el video, bajos y con "ducking": bajan solos cuando habla la voz
/// y suben un poco en las pausas (la mezcla está en <see cref="AudioMix.Mix"/>).
/// </summary>
public static class VideoMusic
{
    /// <summary>Volumen de la música respecto de la voz (0,2 ≈ −14 dB). 0 = sin música.
    /// Era 0,12: las ediciones que sirvieron de referencia la llevan a −7/−9 dB (15-dic-2026).</summary>
    public const double DefaultVolume = 0.2;

    /// <summary>
    /// Empareja los temas entre sí: uno venía 20 dB más bajo que los otros y el final del video
    /// quedaba casi sin música (15-dic-2026). La ventana es de 15 s: no se oye bombear.
    /// </summary>
    public const string LevelFilter = "dynaudnorm=f=500:g=31:p=0.6:m=25:r=0.12";

    /// <summary>Fundido cruzado entre tracks.</summary>
    public const double CrossfadeSeconds = 3;

    /// <summary>
    /// <paramref name="count"/> tracks distintos del mood, empezando en un punto
    /// fijo por video (hash de <paramref name="seed"/>): el mismo plan suena igual
    /// al re-renderizar, videos distintos rotan. Público para tests.
    /// </summary>
    public static IReadOnlyList<ReelTrack> PickTracks(string? mood, string seed, int count, IReadOnlyList<ReelTrack>? library = null)
    {
        library ??= ReelMusicService.Library;
        var key = string.IsNullOrWhiteSpace(mood) ? "dark" : mood.Trim().ToLowerInvariant();
        var candidates = library.Where(t => t.Mood == key).ToList();
        if (candidates.Count == 0) candidates = [.. library];

        var hash = 0;
        foreach (var c in seed) hash = unchecked(hash * 31 + c);
        var start = Math.Abs(hash % candidates.Count);
        return Enumerable.Range(0, Math.Min(count, candidates.Count))
            .Select(i => candidates[(start + i) % candidates.Count]).ToList();
    }

    /// <summary>Une los tracks (cada uno desde su StartSeconds) con fundido cruzado. Público para tests.</summary>
    public static List<string> MusicBedArgs(IReadOnlyList<(string Path, int StartSeconds)> tracks, string output,
        IReadOnlyList<double>? lengths = null)
    {
        var args = new List<string> { "-y" };
        for (var i = 0; i < tracks.Count; i++)
        {
            var (path, start) = tracks[i];
            // Con largo fijo (un tema por tramo del guion): en loop y cortado ahí, más lo que se come el fundido.
            if (lengths is not null)
                args.AddRange(["-stream_loop", "-1", "-t", (lengths[i] + (i + 1 < tracks.Count ? CrossfadeSeconds : 0)).ToString("0.###", CultureInfo.InvariantCulture)]);
            if (start > 0) args.AddRange(["-ss", start.ToString(CultureInfo.InvariantCulture)]);
            args.AddRange(["-i", path]);
        }
        var filter = new StringBuilder();
        for (var i = 0; i < tracks.Count; i++)
            filter.Append($"[{i}:a]aformat=sample_rates=48000:channel_layouts=stereo[t{i}];");
        var last = "t0";
        var d = CrossfadeSeconds.ToString(CultureInfo.InvariantCulture);
        for (var i = 1; i < tracks.Count; i++)
        {
            filter.Append($"[{last}][t{i}]acrossfade=d={d}[x{i}];");
            last = $"x{i}";
        }
        // La última etiqueta (o la única, con un solo track) pasa a ser la salida.
        args.AddRange(["-filter_complex", filter.ToString().TrimEnd(';').Replace($"[{last}]", "[out]"),
            "-map", "[out]", "-c:a", "pcm_s16le", output]);
        return args;
    }

}
