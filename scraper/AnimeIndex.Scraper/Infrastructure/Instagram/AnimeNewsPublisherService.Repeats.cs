using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeIndex.Api.Data.Entities;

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

    public static string PublishedTitlesPrompt(IReadOnlyList<string> titles) =>
        titles.Count == 0
            ? string.Empty
            : "\nYa publicamos estos anuncios (algunos con el título en japonés):\n" +
              string.Concat(titles.Select(t => $"- {Truncate(t, 100)}\n")) +
              "En \"repetidas\" listá los números de las noticias que cuentan EL MISMO anuncio que uno de esos, y no " +
              "elijas ninguna. Dos noticias de la lista que cuentan lo mismo ENTRE SÍ no son repetidas: solo cuenta lo " +
              "ya publicado. Otra novedad de la misma obra (un tráiler nuevo, otra fecha) NO es repetida. Ante la " +
              "duda, no la listes.\n";

    /// <summary>
    /// Las que una corrida anterior descartó por repetidas. Sin una respuesta de la
    /// IA que las libere siguen descartadas: la heurística no sabe qué se publicó.
    /// Público estático para tests.
    /// </summary>
    public static IReadOnlySet<int> DiscardedAsRepeated(IReadOnlyList<AnimeNewsItem> items) =>
        Enumerable.Range(0, items.Count).Where(i => items[i].ErrorMessage == RepeatedReason).ToHashSet();

    /// <summary>
    /// De las que la IA marcó como repetidas (y las descartadas antes, que se
    /// comprueban siempre), las que de verdad lo son: tienen que hablar de una
    /// obra ya publicada. Si los títulos no comparten el nombre se le pregunta de
    /// nuevo a la IA solo por esas, porque la misma obra puede venir en japonés,
    /// en romaji o en inglés ("My Bias is Obsessed with Me" es "Oshi no Ichizu
    /// Sugiru Shuuchaku wo…"). Si esa consulta falla, cada dudosa queda como
    /// estaba: la nueva sigue en carrera y la descartada, descartada.
    /// </summary>
    public static async Task<IReadOnlySet<int>> ConfirmRepeatsAsync(
        IReadOnlyList<AnimeNewsItem> items, IReadOnlySet<int> flagged, IReadOnlyList<string> published,
        Func<string, string, Task<string>> ask, CancellationToken ct = default)
    {
        if (published.Count == 0) return new HashSet<int>();

        var discarded = DiscardedAsRepeated(items);
        var suspects = flagged.Union(discarded).ToList();
        var confirmed = suspects.Where(i => published.Any(p => NamesSameWork(items[i].Title, p))).ToHashSet();
        var doubtful = suspects.Except(confirmed).Order().ToList();
        if (doubtful.Count == 0) return confirmed;

        var question =
            "PUBLICADAS:\n" + string.Concat(published.Select((p, n) => $"P{n}: {Truncate(p, 150)}\n")) +
            "NOTICIAS:\n" + string.Join("\n", doubtful.Select((d, n) =>
                $"{n}: {items[d].Title}" +
                (string.IsNullOrWhiteSpace(items[d].Summary) ? "" : $" — {Truncate(items[d].Summary!, 200)}")));
        try
        {
            foreach (var n in ParseSameWork(await ask(SameWorkPrompt, question), doubtful.Count, published.Count))
                confirmed.Add(doubtful[n]);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Incluye el timeout de HttpClient, que llega como TaskCanceledException.
            confirmed.UnionWith(doubtful.Where(discarded.Contains));
        }
        return confirmed;
    }

    // Pide traducir cada título ANTES de decidir: con una lista pelada de números
    // la respuesta cambiaba de una corrida a otra. El 24-dic-2026 "The Demons Are
    // Planning Something Good" (『魔のものたちは企てる』, publicada a las 8) quedó
    // descartada a las 12 y de vuelta en carrera a las 14.
    private const string SameWorkPrompt =
        "Decí cuáles de las NOTICIAS hablan de una obra de anime que ya aparece en PUBLICADAS. La misma obra puede " +
        "estar con su título en japonés, en romaji, en inglés o en español. Para cada noticia escribí primero el " +
        "nombre de la obra en japonés y su traducción literal al español, traducí también los nombres de PUBLICADAS " +
        "y recién ahí compará. Que coincidan la fecha, el tipo de anuncio o el género no alcanza. Si ninguna es la " +
        "misma obra, o no estás seguro, \"publicada\" va en null. Respondé SOLO un JSON con todas las noticias: " +
        "{\"noticias\": [{\"n\": <número de NOTICIAS>, \"japones\": \"...\", \"traduccion\": \"...\", " +
        "\"publicada\": <número de PUBLICADAS, sin la P, o null>}]}";

    /// <summary>Las noticias que la IA emparejó con una publicada que existe. Público estático para tests.</summary>
    public static IReadOnlySet<int> ParseSameWork(string response, int newsCount, int publishedCount)
    {
        using var doc = JsonDocument.Parse(response);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("noticias", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new JsonException("La respuesta no trae \"noticias\"");
        return list.EnumerateArray()
            .Where(e => IndexOf(e, "publicada", publishedCount) is not null)
            .Select(e => IndexOf(e, "n", newsCount))
            .OfType<int>()
            .ToHashSet();
    }

    private static int? IndexOf(JsonElement e, string property, int count) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v)
        && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) && i >= 0 && i < count
            ? i
            : null;

    /// <summary>
    /// ¿Los dos títulos nombran la misma obra sin lugar a dudas? Tienen que
    /// compartir más de la mitad del nombre más corto. Con una sola palabra en
    /// común alcanzaba, y "Otherworldly Munchkin suma dos voces" quedó descartada
    /// contra "The Long Summer of August 31 suma a ocho" (24-dic-2026). Un false no
    /// descarta nada: esos títulos se le preguntan a la IA. Público estático para tests.
    /// </summary>
    public static bool NamesSameWork(string a, string b)
    {
        if (QuotedNames(a).Intersect(QuotedNames(b)).Any()) return true;
        var (x, y) = (WorkWords(a), WorkWords(b));
        return x.Intersect(y).Count() * 2 > Math.Min(x.Count, y.Count);
    }

    // El nombre de la obra va con mayúscula o con número; los verbos y
    // sustantivos del titular, no.
    private static HashSet<string> WorkWords(string title) =>
        TrailerDownloadService.SignificantWords(title)
            .Where(w => !char.IsLower(w[0]))
            .Select(TrailerDownloadService.Normalize)
            .Where(w => !HeadlineWords.Contains(w) && !OfficialChannels.HasJapanese(w))
            .ToHashSet();

    // El japonés no separa palabras (y "メインPV" lo llevan todos): vale solo
    // el nombre de la obra, que va entre 「」 o 『』.
    private static IEnumerable<string> QuotedNames(string title) =>
        JapaneseTitleRegex().Matches(title).Select(m => m.Groups[1].Value.Trim());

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
