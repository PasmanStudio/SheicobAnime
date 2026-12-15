using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AnimeIndex.Scraper.Infrastructure.YouTube;

/// <summary>Texto animado que va ENCIMA del metraje (dato, fecha, cita).</summary>
public sealed record EditCard(string Title, string? Detail);

/// <summary>Una toma de la línea de tiempo que monta Scripts/edit.py.</summary>
public sealed class EditShot
{
    /// <summary>clip (tramo de video) | image (ilustración que llena el cuadro) | layer (recorte o póster sobre un fondo).</summary>
    public string Kind { get; set; } = "clip";
    public int Frames { get; set; }

    /// <summary>Cómo entra: cut | zoom | whip | flash | impact | dip (ver <see cref="EditTimeline.ChooseCuts"/>).</summary>
    public string Cut { get; set; } = "cut";
    public string? Path { get; set; }
    public double Start { get; set; }
    public double Length { get; set; }
    /// <summary>Borde con subtítulos quemados que el editor recorta: "bottom" | "top".</summary>
    public string? Subs { get; set; }
    public string? Mood { get; set; }
    /// <summary>La narración habla del pasado: color de recuerdo.</summary>
    public bool Past { get; set; }
    public string? Bg { get; set; }
    public string? Fg { get; set; }
    /// <summary>Segundo personaje (apertura con dos protagonistas).</summary>
    public string? Fg2 { get; set; }
    public string? Label { get; set; }
    public EditCard? Card { get; set; }
    public List<string>? Hook { get; set; }
    /// <summary>El plano vuelve a salir: otro encuadre, para que no se lea como repetido.</summary>
    public bool Again { get; set; }
    /// <summary>Fondo de la pantalla final: lento, oscurecido y fuera de foco.</summary>
    public bool End { get; set; }
    public int Seed { get; set; }

    /// <summary>Escena de la narración (0..n-1). No viaja al editor: es para elegir los cortes.</summary>
    [JsonIgnore] public int Scene { get; set; }
}

/// <summary>
/// La gramática del montaje, sin red ni archivos. Sale de medir un Short de
/// referencia cuadro por cuadro (15-dic-2026): de 31 cortes, 27 son secos; los zooms
/// con desenfoque van encadenados en los momentos fuertes, y el arranque corta cada
/// 1,3 s contra 2 a 5 s del resto. Determinístico: el mismo plan da el mismo montaje.
/// </summary>
public static partial class EditTimeline
{
    /// <summary>El gancho: los primeros segundos van con más transiciones.</summary>
    public const double IntroSeconds = 14;

    /// <summary>Entre dos transiciones llamativas, fuera del arranque.</summary>
    public const double MinAccentGap = 4.5;

    /// <summary>Sin ninguna transición llamativa por más de esto, va una.</summary>
    public const double MaxPlainRun = 13;

    /// <summary>
    /// Elige cómo entra cada toma. La mayoría son cortes secos; va una transición cuando
    /// cambia el tema, entra un personaje o un dato, o sube el tono. Público para tests.
    /// </summary>
    public static void ChooseCuts(IReadOnlyList<EditShot> shots, IReadOnlyList<string> narrations, int fps)
    {
        double at = 0, lastAccent = 0, lastImpact = -100, lastDip = -100;
        var turn = 0;
        for (var k = 0; k < shots.Count; k++)
        {
            var s = shots[k];
            var newScene = k == 0 || shots[k - 1].Scene != s.Scene;
            var mood = (s.Mood ?? "").ToLowerInvariant();
            var since = at - lastAccent;
            string cut;
            if (k == 0) cut = "cut";
            else if (at < IntroSeconds) cut = (k % 5) switch { 1 or 2 => "zoom", 4 => "flash", _ => "cut" };
            else if (s.Kind == "layer" && since >= 2) cut = turn++ % 2 == 0 ? "whip" : "zoom";
            else if (Strong().IsMatch(mood) && at - lastImpact >= 24 && since >= 2.5) cut = "impact";
            else if (since < MinAccentGap) cut = "cut";
            else if (newScene && TopicChange().IsMatch(narrations[s.Scene])) cut = "zoom";
            else if (newScene && Sad().IsMatch(mood) && at - lastDip >= 45) cut = "dip";
            else if (Strong().IsMatch(mood)) cut = "flash";
            else if (since >= MaxPlainRun) cut = (turn++ % 3) switch { 0 => "zoom", 1 => "whip", _ => "flash" };
            else cut = "cut";

            s.Cut = cut;
            if (cut != "cut") lastAccent = at;
            if (cut == "impact") lastImpact = at;
            if (cut == "dip") lastDip = at;
            at += (double)s.Frames / fps;
        }
    }

    /// <summary>La escena cuenta algo que ya pasó. Público para tests.</summary>
    public static bool TalksAboutThePast(string narration) => Past().IsMatch(narration);

    /// <summary>
    /// Título de apertura en una o dos líneas parejas: lo que va antes del primer
    /// "|", sin los ":" que lo parten ("Cyberpunk: Edgerunners 2…"). Público para tests.
    /// </summary>
    public static List<string> HookLines(string title)
    {
        var text = title.Split('|')[0].Trim().TrimEnd('.', ':', ',').ToUpper(CultureInfo.GetCultureInfo("es"));
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        if (text.Length <= 16 || words.Length == 1) return [text];
        // El corte que deja las dos líneas más parejas.
        var best = Enumerable.Range(1, words.Length - 1)
            .OrderBy(i => Math.Abs(string.Join(' ', words.Take(i)).Length - string.Join(' ', words.Skip(i)).Length)).First();
        return [string.Join(' ', words.Take(best)), string.Join(' ', words.Skip(best))];
    }

    /// <summary>
    /// Palabras de la narración tal como se escriben, con su inicio y fin en segundos:
    /// <paramref name="starts"/> tiene un tiempo por palabra de <see cref="ShotTiming.Tokens"/>
    /// ("'Watson',' " es una palabra en pantalla y un token; "2077:" también). Público para tests.
    /// </summary>
    public static List<(string Word, double Start, double End)> DisplayWords(string narration, IReadOnlyList<double> starts,
        double sceneStart, double sceneEnd)
    {
        var result = new List<(string Word, double Start, double End)>();
        var token = 0;
        foreach (var raw in narration.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var count = ShotTiming.Tokens(raw).Count;
            if (count == 0)
            {
                if (result.Count > 0) result[^1] = result[^1] with { Word = result[^1].Word + " " + raw };
                continue;
            }
            if (token >= starts.Count) break;
            var at = sceneStart + starts[token];
            if (result.Count > 0) result[^1] = result[^1] with { End = at };
            result.Add((raw, at, sceneEnd));
            token += count;
        }
        return result;
    }

    [GeneratedRegex(@"^\W*(ahora|pero|sin embargo|primero|segundo|por otro lado|y luego|después|entonces|al final|finalmente|hablemos|la historia|el videoclip|y es que|y aquí|así)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TopicChange();

    [GeneratedRegex("acción|explos|violen|furia|rabia|caó|agres|épic|eufór|intens", RegexOptions.CultureInvariant)]
    private static partial Regex Strong();

    [GeneratedRegex("trist|melanc|dolor|desol|soledad", RegexOptions.CultureInvariant)]
    private static partial Regex Sad();

    [GeneratedRegex(@"\b(su pasado|del pasado|flashback|antigua gloria|en otro tiempo|años atrás)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Past();
}
