using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnimeIndex.Scraper.Infrastructure.Instagram;

// Noticias que cuentan un anuncio ya publicado. La IA las señala y el código lo
// comprueba: el 23-dic-2026 marcó como repetidas Medalist (en tres fuentes),
// Ikki Tousen, A Returner's Magic y My Bias, que nunca se habían publicado, y
// quedaron descartadas para siempre.
public partial class AnimeNewsPublisherService
{
    /// <summary>
    /// Motivo guardado en la noticia. No es definitivo: mientras la noticia siga
    /// vigente vuelve al pool y se evalúa de nuevo en cada corrida.
    /// </summary>
    public const string RepeatedReason = "Repite una noticia ya publicada";

    /// <summary>Una noticia que la IA cree repetida y el número del reel publicado al que se refiere.</summary>
    public readonly record struct RepeatedClaim(int Item, int? Published);

    public static string PublishedTitlesPrompt(IReadOnlyList<string> titles) =>
        titles.Count == 0
            ? string.Empty
            : "\nYa publicamos estos anuncios (algunos con el título en japonés):\n" +
              string.Concat(titles.Select((t, i) => $"P{i}: {Truncate(t, 100)}\n")) +
              "En \"repetidas\" listá las noticias que cuentan EL MISMO anuncio que uno de esos, cada una como " +
              "{\"noticia\": <número de la lista>, \"publicado\": <número P>}, y no elijas ninguna. Dos noticias de la " +
              "lista que cuentan lo mismo ENTRE SÍ no son repetidas: solo cuenta lo ya publicado. Otra novedad de la " +
              "misma obra (un tráiler nuevo, otra fecha) NO es repetida. Ante la duda, no la listes.\n";

    /// <summary>
    /// Lee "repetidas" de la respuesta del selector. Acepta también números
    /// sueltos, sin el publicado al que se refieren. Público estático para tests.
    /// </summary>
    public static IReadOnlyList<RepeatedClaim> ParseRepeated(string response, int items, int published)
    {
        using var doc = JsonDocument.Parse(response);
        if (!doc.RootElement.TryGetProperty("repetidas", out var list) || list.ValueKind != JsonValueKind.Array)
            return [];

        var claims = new List<RepeatedClaim>();
        foreach (var e in list.EnumerateArray())
        {
            var isPair = e.ValueKind == JsonValueKind.Object;
            var item = isPair ? Index(e, "noticia", items) : IndexOf(e, items);
            if (item is { } i)
                claims.Add(new RepeatedClaim(i, isPair ? Index(e, "publicado", published) : null));
        }
        return claims;

        static int? Index(JsonElement e, string name, int count) =>
            e.TryGetProperty(name, out var value) ? IndexOf(value, count) : null;

        static int? IndexOf(JsonElement e, int count) =>
            e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var i) && i >= 0 && i < count ? i : null;
    }

    /// <summary>
    /// ¿Se sostiene que <paramref name="title"/> repite algo publicado? Los dos
    /// títulos tienen que nombrar la misma obra. Si uno está en japonés las
    /// palabras no se pueden comparar: ahí alcanza con que la IA haya dicho a
    /// cuál publicado se refiere. Público estático para tests.
    /// </summary>
    public static bool IsRepeatConfirmed(string title, int? claimed, IReadOnlyList<string> published)
    {
        if (claimed is not { } p) return published.Any(t => NamesSameWork(title, t));
        return NamesSameWork(title, published[p])
               || OfficialChannels.HasJapanese(title) != OfficialChannels.HasJapanese(published[p]);
    }

    private static bool NamesSameWork(string a, string b) => WorkWords(a).Overlaps(WorkWords(b));

    private static HashSet<string> WorkWords(string title)
    {
        var words = TrailerDownloadService.SignificantWords(title)
            .Select(TrailerDownloadService.Normalize)
            .Where(w => !HeadlineWords.Contains(w) && !OfficialChannels.HasJapanese(w));
        // El japonés no separa palabras (y "メインPV" lo llevan todos): vale solo
        // el nombre de la obra, que va entre 「」 o 『』.
        var quoted = JapaneseTitleRegex().Matches(title).Select(m => m.Groups[1].Value.Trim());
        return [.. words, .. quoted];
    }

    // Palabras de titular que se repiten entre obras distintas y que el
    // extractor de la búsqueda de video no filtra.
    private static readonly HashSet<string> HeadlineWords = new(StringComparer.Ordinal)
    {
        "principal", "completo", "completa", "tema", "apertura", "cierre", "cancion", "japon", "japones",
        "japonesa", "cines", "cine", "television", "estudio", "version", "produccion", "personaje", "personajes",
        "tercera", "tercer", "cuarta", "quinta", "final", "film", "season", "announcement", "production",
        "main", "key", "real", "vivo", "air", "mundial", "historia", "todo", "dia", "ano", "mes",
    };

    [GeneratedRegex(@"[「『]([^」』]{2,})[」』]")]
    private static partial Regex JapaneseTitleRegex();
}
