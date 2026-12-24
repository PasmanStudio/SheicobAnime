using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AnimeIndex.Scraper.Infrastructure.AiRewrite;

/// <summary>Una tarjeta de dato del reel: "CUÁNDO" / "Julio de 2027" / "Temporada 3".</summary>
public sealed record NewsFact(string Etiqueta, string Dato, string? Detalle = null);

/// <summary>
/// Los datos que van apareciendo durante el reel. Se queman sobre el video, así
/// que ninguno pasa si tiene un número o un mes que no está en el material:
/// los modelos completan fechas y temporadas plausibles con demasiada facilidad.
/// </summary>
public static partial class NewsFacts
{
    public const int MaxFacts = 6;
    private const int MaxLabel = 20, MaxValue = 32, MaxDetail = 52;

    /// <summary>Etiquetas válidas para el chip. Fuera de la lista, "NOTICIAS".</summary>
    private static readonly HashSet<string> Types =
        ["TRÁILER", "ESTRENO", "PELÍCULA", "TEMPORADA", "ANUNCIO", "MÚSICA", "MANGA", "LIVE ACTION", "VIDEOJUEGO", "DOBLAJE"];

    public static string TypeOrDefault(string? raw)
    {
        var t = raw?.Trim().ToUpperInvariant();
        return t is not null && Types.Contains(t) ? t : "NOTICIAS";
    }

    /// <summary>Deja solo los datos completos, distintos y respaldados por el material.</summary>
    public static List<NewsFact> Clean(IEnumerable<NewsFact>? raw, string material)
    {
        var facts = new List<NewsFact>();
        var seen  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in raw ?? [])
        {
            // Lo que no entra se descarta entero: mejor un dato menos que uno cortado.
            var label = NewsRewriteService.ShortMeta(f.Etiqueta, MaxLabel);
            var value = NewsRewriteService.ShortMeta(f.Dato, MaxValue);
            if (label is null || value is null || !IsGrounded($"{label} {value}", material)) continue;
            var detail = NewsRewriteService.ShortMeta(f.Detalle, MaxDetail);
            if (detail is not null && !IsGrounded(detail, material)) detail = null;
            if (!seen.Add(value)) continue;
            facts.Add(new NewsFact(label, value, detail));
            if (facts.Count == MaxFacts) break;
        }
        return facts;
    }

    /// <summary>
    /// Las tarjetas del reel: los datos de la IA más cuándo y dónde si no estaban.
    /// Con menos de dos se suma la frase de resumen. Vacío = no hay nada que contar.
    /// </summary>
    public static IReadOnlyList<NewsFact> CardsFor(NewsContent content)
    {
        var cards = (content.Datos ?? []).ToList();
        void AddIfMissing(string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            // "Verano 2027" ya está dicho si otra tarjeta dice "Verano de 2027".
            var words = Words(value);
            if (cards.Any(c => c.Etiqueta.StartsWith(label, StringComparison.OrdinalIgnoreCase)
                            || words.IsSubsetOf(Words($"{c.Dato} {c.Detalle}")))) return;
            cards.Add(new NewsFact(label, char.ToUpperInvariant(value[0]) + value[1..]));
        }
        AddIfMissing("CUÁNDO", content.Cuando);
        AddIfMissing("DÓNDE", content.Donde);
        if (cards.Count < 2 && !string.IsNullOrWhiteSpace(content.Resumen))
            cards.Insert(0, new NewsFact("LA NOTICIA", content.Resumen));
        return cards.Take(MaxFacts).ToList();
    }

    private static HashSet<string> Words(string text) =>
        Normalize(text).Split([' ', ',', '.', '·', '('], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w is not ("de" or "del" or "el" or "la" or "en")).ToHashSet();

    /// <summary>True si todos los números y meses de <paramref name="text"/> están en el material.</summary>
    public static bool IsGrounded(string text, string material)
    {
        var source  = Normalize(material);
        var numbers = NumberRegex().Matches(source).Select(m => m.Value.TrimStart('0')).ToHashSet();
        var target  = Normalize(text);

        foreach (Match m in NumberRegex().Matches(target))
        {
            var n = m.Value.TrimStart('0');
            if (n.Length == 0 || numbers.Contains(n)) continue;
            // "tercera temporada", "third season" y "Season III" respaldan un 3.
            if (int.TryParse(n, out var i) && i >= 1 && i <= NumberWords.Length
                && NumberWords[i - 1].Any(w => HasWord(source, w))) continue;
            return false;
        }

        for (var i = 0; i < Months.Length; i++)
        {
            if (!HasWord(target, Months[i].Es)) continue;
            var k = i + 1;
            if (HasWord(source, Months[i].Es) || HasWord(source, Months[i].En) || HasWord(source, Months[i].En[..3])
                || Regex.IsMatch(source, $@"(?<!\d)0?{k}\s*月")
                || Regex.IsMatch(source, $@"\d[-/.]0?{k}(?!\d)|(?<!\d)0?{k}[-/.]\d")) continue;
            return false;
        }
        return true;
    }

    /// <summary>Minúsculas, sin tildes, dígitos de ancho completo a ASCII y sin separador de miles.</summary>
    private static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s.Normalize(NormalizationForm.FormKC).Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(c));
        return ThousandsRegex().Replace(sb.ToString(), "");
    }

    private static bool HasWord(string text, string word) =>
        Regex.IsMatch(text, $@"(?<![a-z]){Regex.Escape(word)}(?![a-z])");

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"(?<=\d)[.,](?=\d{3}(?!\d))")]
    private static partial Regex ThousandsRegex();

    private static readonly string[][] NumberWords =
    [
        ["uno", "una", "un", "primer", "primera", "primero", "one", "first", "i"],
        ["dos", "segunda", "segundo", "two", "second", "ii"],
        ["tres", "tercera", "tercer", "tercero", "three", "third", "iii"],
        ["cuatro", "cuarta", "cuarto", "four", "fourth", "iv"],
        ["cinco", "quinta", "quinto", "five", "fifth", "v"],
        ["seis", "sexta", "sexto", "six", "sixth", "vi"],
        ["siete", "septima", "septimo", "seven", "seventh", "vii"],
        ["ocho", "octava", "octavo", "eight", "eighth", "viii"],
        ["nueve", "novena", "noveno", "nine", "ninth", "ix"],
        ["diez", "decima", "decimo", "ten", "tenth", "x"],
    ];

    private static readonly (string Es, string En)[] Months =
    [
        ("enero", "january"), ("febrero", "february"), ("marzo", "march"), ("abril", "april"),
        ("mayo", "may"), ("junio", "june"), ("julio", "july"), ("agosto", "august"),
        ("septiembre", "september"), ("octubre", "october"), ("noviembre", "november"), ("diciembre", "december"),
    ];
}
