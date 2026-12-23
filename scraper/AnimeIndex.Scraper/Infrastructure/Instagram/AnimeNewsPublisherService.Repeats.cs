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
    /// ¿Se sostiene que <paramref name="title"/> repite algo publicado? True si
    /// los dos títulos nombran la misma obra; false si la IA no dijo a cuál se
    /// refiere y ninguno coincide. Null cuando las palabras no alcanzan para
    /// decidir: la misma obra puede venir en japonés, en romaji o en inglés
    /// ("My Bias is Obsessed with Me" es "Oshi no Ichizu Sugiru Shuuchaku wo…").
    /// Público estático para tests.
    /// </summary>
    public static bool? IsRepeat(string title, int? claimed, IReadOnlyList<string> published)
    {
        if (claimed is not { } p) return published.Any(t => NamesSameWork(title, t));
        return NamesSameWork(title, published[p]) ? true : null;
    }

    /// <summary>
    /// De las que la IA marcó como repetidas, las que de verdad lo son. Los pares
    /// que no se resuelven por el nombre se le preguntan de nuevo a la IA, uno
    /// por uno y sin el resto de la lista. Si esa consulta falla, la noticia
    /// sigue en carrera: el mismo video igual no se publica dos veces.
    /// </summary>
    public static async Task<IReadOnlySet<int>> ConfirmRepeatsAsync(
        IReadOnlyList<AnimeNewsItem> items, IReadOnlyList<RepeatedClaim> claims, IReadOnlyList<string> published,
        Func<string, string, Task<string>> ask)
    {
        var confirmed = new HashSet<int>();
        var doubtful = new List<RepeatedClaim>();
        foreach (var claim in claims)
        {
            var verdict = IsRepeat(items[claim.Item].Title, claim.Published, published);
            if (verdict == true) confirmed.Add(claim.Item);
            else if (verdict is null) doubtful.Add(claim);
        }
        if (doubtful.Count == 0) return confirmed;

        var pairs = string.Join("\n", doubtful.Select((d, n) =>
            $"{n}: A = {items[d.Item].Title}" +
            (string.IsNullOrWhiteSpace(items[d.Item].Summary) ? "" : $" ({Truncate(items[d.Item].Summary!, 200)})") +
            $" | B = {published[d.Published!.Value]}"));
        try
        {
            foreach (var n in ParseIndexList(await ask(SameWorkPrompt, pairs), "misma_obra", doubtful.Count))
                confirmed.Add(doubtful[n].Item);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Sin la segunda respuesta quedan solo las que se confirmaron por el nombre.
        }
        return confirmed;
    }

    private const string SameWorkPrompt =
        "Cada línea tiene dos titulares de noticias de anime, A y B. Decí en cuáles los dos hablan de LA MISMA OBRA. " +
        "La misma obra puede aparecer con su título en japonés, en romaji, en inglés o en español: traducí los títulos " +
        "antes de comparar. Que coincidan la fecha, el tipo de anuncio o el género no alcanza. Si no estás seguro, no " +
        "la listes. Respondé SOLO un JSON: {\"misma_obra\": [<números de línea>]}";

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
