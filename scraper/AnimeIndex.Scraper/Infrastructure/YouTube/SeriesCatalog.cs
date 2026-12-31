using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace AnimeIndex.Scraper.Infrastructure.YouTube;

/// <summary>
/// Qué videos oficiales de una serie entran al catálogo. Va en el repo
/// (youtube/catalog/&lt;slug&gt;.json): solo metadatos, nada de metraje. Lo propone
/// <c>--youtube-catalog</c> buscando en canales verificados y lo revisa una persona
/// (<see cref="Approved"/>) antes de bajar nada.
/// </summary>
public sealed class CatalogManifest
{
    public string Series { get; set; } = "";

    /// <summary>
    /// false = propuesta sin revisar: el catálogo no se arma. Revisar ids, temporada
    /// y tipo (y sacar lo que no sea oficial o traiga subtítulos quemados), y poner true.
    /// </summary>
    public bool Approved { get; set; }

    public List<CatalogVideo> Videos { get; set; } = [];

    /// <summary>
    /// Personajes que no están en el elenco de AniList de la serie (AniList no tiene
    /// todavía a los de una temporada nueva): van por nombre, sin retrato.
    /// </summary>
    public List<string> Characters { get; set; } = [];

    /// <summary>Otros nombres con que el guion llama a un personaje: {"Weak Kingsley": ["King"]}.</summary>
    public Dictionary<string, List<string>> Aliases { get; set; } = [];

    public static CatalogManifest Parse(string json) =>
        JsonSerializer.Deserialize<CatalogManifest>(json, VideoPlan.Json) ?? throw new InvalidDataException("manifiesto vacío");

    public string ToJson() => JsonSerializer.Serialize(this, VideoPlan.Json);
}

/// <summary>Un video oficial del manifiesto.</summary>
public sealed class CatalogVideo
{
    /// <summary>Id corto ("s1-trailer", "mv-watson"): prefijo de los planos y nombre del archivo. [a-z0-9-].</summary>
    public string Id { get; set; } = "";

    /// <summary>Id de YouTube (11 caracteres).</summary>
    public string YouTube { get; set; } = "";

    /// <summary>trailer | teaser | pv | mv | opening | ending | clip.</summary>
    public string Kind { get; set; } = "trailer";

    public int? Season { get; set; }
    public string? Channel { get; set; }
    public string? Title { get; set; }

    /// <summary>
    /// Quién aparece y cómo reconocerlo ("el rubio de anteojos rojos es Weak Kingsley"):
    /// va en el pedido a Gemini Vision. Sin esto, en el videoclip «Watson» llamó Maine a
    /// King y Dorio a Avida en casi todos los planos (28-nov-2026).
    /// </summary>
    public string? Notes { get; set; }

    /// <summary>
    /// Página oficial (https) de un video que no está en YouTube, como un clip del TikTok de la
    /// serie. No se baja solo: el archivo, ya en horizontal, se deja en <c>videos/&lt;id&gt;.mp4</c>.
    /// </summary>
    public string? Page { get; set; }

    [JsonIgnore]
    public string Url => Page ?? $"https://www.youtube.com/watch?v={YouTube}";

    /// <summary>De dónde sale el video: un id de YouTube, o una página https si no está ahí.</summary>
    [JsonIgnore]
    public bool HasValidSource => Page is null
        ? IsValidYouTubeId(YouTube)
        : YouTube.Length == 0 && Uri.TryCreate(Page, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    /// <summary>Id de YouTube válido: 11 caracteres [A-Za-z0-9_-]. Público para tests.</summary>
    public static bool IsValidYouTubeId(string id) => Regex.IsMatch(id, "^[A-Za-z0-9_-]{11}$");
}

/// <summary>
/// El catálogo de una serie: cada plano de sus videos oficiales con lo que
/// muestra (descripto una vez con Gemini Vision). Vive FUERA del repo, junto con
/// los videos y los fotogramas (catalog.json + videos/ + frames/ + cast/): el repo
/// es público. Las rutas son relativas a la carpeta del catálogo.
/// </summary>
public sealed class SeriesCatalog
{
    public const string FileName = "catalog.json";

    public int Version { get; set; } = 1;
    public string Series { get; set; } = "";
    public List<CatalogCastMember> Cast { get; set; } = [];
    public List<CatalogSource> Sources { get; set; } = [];
    public List<CatalogShot> Shots { get; set; } = [];

    /// <summary>Carpeta de donde se cargó (no se guarda).</summary>
    [JsonIgnore] public string Dir { get; set; } = "";

    /// <summary>Ruta absoluta de un archivo del catálogo. Acepta "\" (un catálogo armado en Windows y usado en Linux).</summary>
    public string PathOf(string relative) => Path.GetFullPath(Path.Combine(Dir, relative.Replace('\\', '/')));

    /// <summary>Ruta relativa a la carpeta del catálogo, siempre con "/". Público para tests.</summary>
    public static string Relative(string dir, string path) => Path.GetRelativePath(dir, path).Replace('\\', '/');

    public CatalogShot? Find(string id) => Shots.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public CatalogSource? SourceOf(CatalogShot shot) => Sources.FirstOrDefault(s => s.Id == shot.Source);

    /// <summary>
    /// El video trae subtítulos quemados (más de uno de cada cinco planos). Pueden
    /// aparecer en un plano después del fotograma que se describió, así que el editor
    /// recorta abajo en todos los de esa fuente. Público para tests.
    /// </summary>
    public bool HasBurnedSubs(string source)
    {
        var shots = Shots.Where(s => s.Source == source).ToList();
        return shots.Count(s => s.Subs is not null) * 5 > shots.Count;
    }

    /// <summary>Planos que el director puede elegir: descriptos y usables.</summary>
    public IEnumerable<CatalogShot> Usable => Shots.Where(s => s.Desc is not null && s.Usable != false);

    public static SeriesCatalog Load(string dir)
    {
        var path = Path.Combine(dir, FileName);
        var catalog = JsonSerializer.Deserialize<SeriesCatalog>(File.ReadAllText(path), VideoPlan.Json)
            ?? throw new InvalidDataException($"{path} vacío");
        catalog.Dir = Path.GetFullPath(dir);
        return catalog;
    }

    public void Save()
    {
        var tmp = Path.Combine(Dir, FileName + ".tmp");
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, VideoPlan.Json));
        File.Move(tmp, Path.Combine(Dir, FileName), overwrite: true);
    }

    /// <summary>"Cyberpunk: Edgerunners" → "cyberpunk-edgerunners". Público para tests.</summary>
    public static string Slug(string series)
    {
        var slug = string.Join('-', ShotTiming.Tokens(series));
        return slug.Length > 60 ? slug[..60].TrimEnd('-') : slug;
    }

    /// <summary>Id de plano: fuente + número de corte ("s1-trailer-012"). Público para tests.</summary>
    public static string ShotId(string source, int cut) => $"{source}-{cut.ToString("000", CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Planos sin describir en hojas de <paramref name="size"/>, en orden, sin mezclar
    /// fuentes (una hoja = un tramo de un video: el modelo entiende mejor la secuencia).
    /// Público para tests.
    /// </summary>
    public List<List<CatalogShot>> PendingSheets(int size = ContactSheet.Tiles)
    {
        var sheets = new List<List<CatalogShot>>();
        foreach (var group in Shots.Where(s => s.Desc is null).GroupBy(s => s.Source))
            sheets.AddRange(group.Chunk(size).Select(c => c.ToList()));
        return sheets;
    }

    /// <summary>
    /// Aplica la respuesta de Gemini Vision a los planos de una hoja. Los nombres de
    /// personajes se llevan al nombre del elenco ("David" → "David Martinez"); los que
    /// no están en el elenco quedan como vinieron. Devuelve cuántos planos quedaron
    /// descriptos. Público para tests.
    /// </summary>
    public int ApplyDescriptions(IReadOnlyList<CatalogShot> sheet, IReadOnlyList<ShotDescription?> found)
    {
        var applied = 0;
        for (var i = 0; i < sheet.Count && i < found.Count; i++)
        {
            if (found[i] is not { } d || string.IsNullOrWhiteSpace(d.Desc)) continue;
            var shot = sheet[i];
            shot.Desc = d.Desc.Trim();
            shot.Chars = d.Chars.Select(CastName).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            shot.Place = Blank(d.Place);
            shot.Mood = Blank(d.Mood);
            shot.Text = Blank(d.Text);
            // Una placa con logo o texto que se coló como útil.
            if (shot.Chars.Count == 0 && Regex.IsMatch(d.Desc, @"\b(logo|logotipo|créditos|texto en japonés|título de la serie)\b", RegexOptions.IgnoreCase))
                d = d with { Usable = false };
            // Letras grandes encima (título, créditos, lema del tráiler), que no sean marca de agua ni subtítulos.
            if (d.Subs is not ("bottom" or "top") && LettersOnScreen(d.Text) > 11) d = d with { Usable = false };
            // En el tráiler de un juego o un detrás de escena, el texto es publicidad o preguntas, no subtítulos.
            if (SourceOf(shot)?.Kind is "game" or "making" && LettersOnScreen(d.Text) > 9) d = d with { Usable = false };
            // Desnudez: YouTube restringe el video por edad o le saca la monetización.
            shot.Usable = d.Usable && !Regex.IsMatch(d.Desc, @"\b(desnud\w*|topless|genital\w*)\b", RegexOptions.IgnoreCase);
            shot.Subs = d.Subs?.Trim().ToLowerInvariant() is "bottom" or "top" ? d.Subs.Trim().ToLowerInvariant() : null;
            applied++;
        }
        return applied;
    }

    /// <summary>Letras del texto en pantalla sin contar la marca de agua del canal. Público para tests.</summary>
    public static int LettersOnScreen(string? text) =>
        Regex.Replace(text ?? "", "netflix|crunchyroll|cd projekt( red)?|trigger|cyberpunk( 2077)?", "", RegexOptions.IgnoreCase).Count(char.IsLetter);

    /// <summary>El nombre del elenco que corresponde a <paramref name="name"/>, o el mismo nombre.</summary>
    public string CastName(string name)
    {
        var n = name.Trim();
        return Cast.FirstOrDefault(c => VideoRenderService.SameCharacter(n, c.Name))?.Name ?? n;
    }

    private static string? Blank(string? s) =>
        string.IsNullOrWhiteSpace(s) || s.Trim() is "-" or "ninguno" or "ninguna" or "none" or "null" ? null : s.Trim();

    /// <summary>
    /// El catálogo como texto para el director: una línea por plano usable, con
    /// fuente, duración, quién, qué pasa, dónde, tono y texto en pantalla.
    /// Público para tests.
    /// </summary>
    public string ToPromptText(IReadOnlySet<string>? hidden = null)
    {
        var sb = new StringBuilder();
        foreach (var source in Sources)
        {
            var shots = Usable.Where(s => s.Source == source.Id && hidden?.Contains(s.Id) != true).ToList();
            if (shots.Count == 0) continue;
            sb.Append(CultureInfo.InvariantCulture,
                $"## {source.Id}: {source.Label ?? source.Kind}{(source.Season is { } t ? $" (temporada {t})" : "")}\n");
            foreach (var s in shots)
            {
                sb.Append(CultureInfo.InvariantCulture, $"{s.Id} [{s.Length:F1}s] ");
                if (s.Chars.Count > 0) sb.Append('{').Append(string.Join(", ", s.Chars)).Append("} ");
                sb.Append(s.Desc);
                if (s.Place is not null) sb.Append(" | lugar: ").Append(s.Place);
                if (s.Mood is not null) sb.Append(" | tono: ").Append(s.Mood);
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }
}

public sealed class CatalogCastMember
{
    public string Name { get; set; } = "";
    /// <summary><see cref="CatalogManifest.Aliases"/> del personaje.</summary>
    public List<string>? Aliases { get; set; }
    /// <summary>Retrato de AniList, relativo a la carpeta del catálogo.</summary>
    public string? Image { get; set; }
}

public sealed class CatalogSource
{
    public string Id { get; set; } = "";
    public string YouTube { get; set; } = "";
    public string Kind { get; set; } = "trailer";
    public int? Season { get; set; }
    public string? Label { get; set; }
    /// <summary><see cref="CatalogVideo.Notes"/> del manifiesto.</summary>
    public string? Notes { get; set; }
    /// <summary>El video, relativo a la carpeta del catálogo (videos/&lt;id&gt;.mp4).</summary>
    public string File { get; set; } = "";
    public double Duration { get; set; }
}

/// <summary>Un plano del catálogo: dónde está en su video y qué muestra.</summary>
public sealed class CatalogShot
{
    public string Id { get; set; } = "";
    public string Source { get; set; } = "";
    public double Start { get; set; }
    public double Length { get; set; }
    /// <summary>Fotograma central, relativo a la carpeta del catálogo.</summary>
    public string Still { get; set; } = "";
    /// <summary>Mismo número = mismo plano en otra fuente (un teaser repite planos del tráiler).</summary>
    public int Moment { get; set; }

    /// <summary>Qué pasa, en una frase (null = todavía sin describir).</summary>
    public string? Desc { get; set; }
    public List<string> Chars { get; set; } = [];
    public string? Place { get; set; }
    public string? Mood { get; set; }
    /// <summary>Texto en pantalla (logos, créditos, subtítulos quemados).</summary>
    public string? Text { get; set; }
    /// <summary>false = título, créditos, negro, placa de texto: no se muestra.</summary>
    public bool? Usable { get; set; }

    /// <summary>
    /// Texto chico quemado en un borde (subtítulos, nombre del personaje): "bottom",
    /// "top" o null. El plano sirve: el editor recorta ese borde. La marca de agua de
    /// una esquina no cuenta.
    /// </summary>
    public string? Subs { get; set; }
}

/// <summary>Lo que Gemini Vision dice de un plano de una hoja de contacto.</summary>
public sealed record ShotDescription(string Desc, IReadOnlyList<string> Chars, string? Place, string? Mood, string? Text, bool Usable, string? Subs = null);

/// <summary>Hojas de contacto: varios planos numerados en una imagen, y el elenco con nombres.</summary>
public static class ContactSheet
{
    /// <summary>Seis por hoja y grandes: con doce chicos el modelo confundía a los personajes.</summary>
    public const int Tiles = 6;
    private const int Cols = 3, TileW = 640, TileH = 360, Pad = 6;

    /// <summary>
    /// Respuesta de Gemini Vision → una descripción por plano de la hoja, por su
    /// número (1..<paramref name="count"/>). Acepta {"shots":[…]} o la lista sola, y
    /// "chars" como lista o texto separado por comas. Lo que falta queda null.
    /// Público para tests.
    /// </summary>
    public static List<ShotDescription?> ParseDescriptions(string json, int count)
    {
        var result = Enumerable.Repeat<ShotDescription?>(null, count).ToList();
        using var doc = JsonDocument.Parse(AiRewrite.GeminiClient.StripCodeFences(json));
        var list = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
            : doc.RootElement.TryGetProperty("shots", out var s) && s.ValueKind == JsonValueKind.Array ? s
            : throw new InvalidDataException("la respuesta no trae \"shots\"");
        var position = 0;
        foreach (var item in list.EnumerateArray())
        {
            position++;
            if (item.ValueKind != JsonValueKind.Object) continue;
            var n = item.TryGetProperty("n", out var nv) && nv.TryGetInt32(out var parsed) ? parsed : position;
            if (n < 1 || n > count) continue;
            var desc = Str(item, "desc");
            if (string.IsNullOrWhiteSpace(desc)) continue;
            var chars = new List<string>();
            if (item.TryGetProperty("chars", out var c))
            {
                if (c.ValueKind == JsonValueKind.Array)
                    chars.AddRange(c.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
                else if (c.ValueKind == JsonValueKind.String)
                    chars.AddRange(c.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            var usable = !item.TryGetProperty("usable", out var u) || u.ValueKind switch
            {
                JsonValueKind.False => false,
                JsonValueKind.String => !(u.GetString() ?? "").Trim().ToLowerInvariant().StartsWith('n')
                                        && !(u.GetString() ?? "").Trim().Equals("false", StringComparison.OrdinalIgnoreCase),
                _ => true,
            };
            result[n - 1] = new ShotDescription(desc, chars.Where(x => x.Length > 0).ToList(),
                Str(item, "place"), Str(item, "mood"), Str(item, "text"), usable, Str(item, "subs"));
        }
        return result;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Hasta 6 fotogramas en una grilla de 3×2, cada uno con su número grande arriba a la izquierda.</summary>
    public static void Render(IReadOnlyList<string> stills, string output)
    {
        var rows = (stills.Count + Cols - 1) / Cols;
        var w = Cols * TileW + (Cols + 1) * Pad;
        var h = rows * TileH + (rows + 1) * Pad;
        using var surface = SKSurface.Create(new SKImageInfo(w, h));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Black);
        using var font = new SKFont(SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold) ?? SKTypeface.Default, 44);
        using var box = new SKPaint { Color = new SKColor(0, 0, 0, 200) };
        using var ink = new SKPaint { Color = SKColors.Yellow, IsAntialias = true };
        for (var i = 0; i < stills.Count; i++)
        {
            var x = Pad + i % Cols * (TileW + Pad);
            var y = Pad + i / Cols * (TileH + Pad);
            var rect = new SKRect(x, y, x + TileW, y + TileH);
            using (var bitmap = SKBitmap.Decode(stills[i]))
                if (bitmap is not null)
                    canvas.DrawBitmap(bitmap, Fit(bitmap.Width, bitmap.Height, rect));
            var label = (i + 1).ToString(CultureInfo.InvariantCulture);
            canvas.DrawRect(new SKRect(x, y, x + 20 + font.MeasureText(label), y + 54), box);
            canvas.DrawText(label, x + 10, y + 44, SKTextAlign.Left, font, ink);
        }
        Save(surface, output);
    }

    /// <summary>El elenco (retrato + nombre debajo), 6 por fila: la referencia para decir quién aparece.</summary>
    public static void RenderCast(IReadOnlyList<(string Name, string Path)> cast, string output)
    {
        const int cols = 6, tw = 200, th = 260, label = 48;
        var rows = Math.Max(1, (cast.Count + cols - 1) / cols);
        using var surface = SKSurface.Create(new SKImageInfo(cols * (tw + Pad) + Pad, rows * (th + label + Pad) + Pad));
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(0x20, 0x20, 0x20));
        using var font = new SKFont(SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold) ?? SKTypeface.Default, 17);
        using var ink = new SKPaint { Color = SKColors.White, IsAntialias = true };
        for (var i = 0; i < cast.Count; i++)
        {
            var x = Pad + i % cols * (tw + Pad);
            var y = Pad + i / cols * (th + label + Pad);
            using (var bitmap = SKBitmap.Decode(cast[i].Path))
                if (bitmap is not null)
                    canvas.DrawBitmap(bitmap, Fit(bitmap.Width, bitmap.Height, new SKRect(x, y, x + tw, y + th)));
            var lines = CardRenderer.Wrap(cast[i].Name, font, tw - 4);
            for (var l = 0; l < Math.Min(2, lines.Count); l++)
                canvas.DrawText(lines[l], x + tw / 2f, y + th + 18 + l * 20, SKTextAlign.Center, font, ink);
        }
        Save(surface, output);
    }

    private static SKRect Fit(float w, float h, SKRect box)
    {
        var scale = Math.Min(box.Width / w, box.Height / h);
        var (fw, fh) = (w * scale, h * scale);
        return new SKRect(box.MidX - fw / 2, box.MidY - fh / 2, box.MidX + fw / 2, box.MidY + fh / 2);
    }

    private static void Save(SKSurface surface, string output)
    {
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
        using var stream = File.Create(output);
        data.SaveTo(stream);
    }
}
