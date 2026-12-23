using AnimeIndex.Scraper.Infrastructure.AiRewrite;
using SkiaSharp;

namespace AnimeIndex.Scraper.Infrastructure.Instagram;

/// <summary>Capas del reel de datos. Las tarjetas miden 1080 × <see cref="InstagramVideoService.CardHeight"/>.</summary>
public sealed record FactsReelLayers(byte[] Frame, IReadOnlyList<byte[]> Cards, byte[] Outro);

/// <summary>
/// El reel "con datos" (dic-2026): título completo arriba, tráiler más grande y,
/// debajo, tarjetas que cambian durante todo el video. Instagram no cuenta como
/// aporte propio un texto que solo resume; sí el que aparece a lo largo del video
/// y suma información (help.instagram.com/1800814370401535).
/// </summary>
public partial class AnimeNewsImageService
{
    private static readonly SKColor CardBg = new(0x06, 0x0E, 0x18, 0xEA);

    private static readonly Lazy<SKTypeface?> PoppinsBold =
        new(() => LoadTypeface("AnimeIndex.Scraper.Resources.Fonts.Poppins-ExtraBold.ttf"));
    private static readonly Lazy<SKTypeface?> PoppinsSemi =
        new(() => LoadTypeface("AnimeIndex.Scraper.Resources.Fonts.Poppins-SemiBold.ttf"));

    /// <summary>Null si la noticia no tiene ningún dato que mostrar: el reel sale en formato clásico.</summary>
    public FactsReelLayers? GenerateFactsReelLayers(NewsContent content)
    {
        var facts = NewsFacts.CardsFor(content);
        if (facts.Count == 0) return null;

        const int width = 1080, height = 1920;
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        // Los velos terminan en los bordes del video: no se oscurece ni un píxel suyo.
        DrawVeil(canvas, 0, InstagramVideoService.FactsBandTop, width);
        DrawVeil(canvas, InstagramVideoService.FactsBandTop + InstagramVideoService.FactsBandHeight, height, width);

        // El PNG del logo trae aire arriba: lo visible empieza en y≈262.
        DrawLogoTop(canvas, width, height, 1f, 230);
        DrawChip(canvas, NewsFacts.TypeOrDefault(content.Tipo), 70, 250);

        var (lines, size) = WrapFit(HookTextFor(content).ToUpperInvariant(),
            96, 58, 940, maxLines: 2, bold: true, display: true);
        var lineH = size * 1.08f;
        // Apoyado abajo: con una línea o cuerpo chico, el aire queda arriba y no contra el video.
        var first = InstagramVideoService.FactsBandTop - 22 - (lines.Count - 1) * lineH;
        for (var i = 0; i < lines.Count; i++)
            DrawLines(canvas, [lines[i]], 70, first + i * lineH, size,
                lines.Count > 1 && i == lines.Count - 1 ? Accent : TextWhite, lineH, display: true, bold: true);

        return new FactsReelLayers(
            EncodePng(surface),
            facts.Select(RenderFactCard).ToList(),
            RenderFactCard(new NewsFact("MÁS NOTICIAS ASÍ", $"@{Handle.TrimStart('@')}", "Seguinos para no perderte los estrenos")));
    }

    private static byte[] RenderFactCard(NewsFact fact)
    {
        const int width = 1080, height = InstagramVideoService.CardHeight;
        const float left = 92, maxWidth = 900;
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        using (var bg = new SKPaint { Color = CardBg, IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(50, 0, 1030, height), 24, 24, bg);
        using (var bar = new SKPaint { Color = Accent, IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(50, 26, 60, height - 26), 5, 5, bar);

        DrawPoppins(canvas, fact.Etiqueta.ToUpperInvariant(), left, 46, 28, Accent, semi: true);

        // Una frase (el resumen) va en dos líneas; un dato, en una sola y grande.
        if (fact.Detalle is null && fact.Dato.Length > 34)
        {
            var (lines, size) = FitPoppins(fact.Dato, 44, 28, maxWidth, 2, semi: true);
            for (var i = 0; i < lines.Count; i++)
                DrawPoppins(canvas, lines[i], left, 102 + i * size * 1.25f, size, TextWhite, semi: true);
            return EncodePng(surface);
        }

        var (value, valueSize) = FitPoppins(fact.Dato, fact.Detalle is null ? 70 : 60, 34, maxWidth, 1, semi: false);
        DrawPoppins(canvas, value[0], left, fact.Detalle is null ? 128 : 110, valueSize, TextWhite, semi: false);
        if (fact.Detalle is not null)
        {
            var (detail, detailSize) = FitPoppins(fact.Detalle, 36, 26, maxWidth, 1, semi: true);
            DrawPoppins(canvas, detail[0], left, 160, detailSize, new SKColor(0xD6, 0xE2, 0xEC), semi: true);
        }
        return EncodePng(surface);
    }

    private static void DrawChip(SKCanvas canvas, string label, float x, float top)
    {
        using var font = PoppinsFont(26, semi: true);
        using var bg   = new SKPaint { Color = Accent, IsAntialias = true };
        using var ink  = new SKPaint { Color = BgBottom, IsAntialias = true };
        canvas.DrawRoundRect(new SKRect(x, top, x + font.MeasureText(label) + 40, top + 44), 10, 10, bg);
        canvas.DrawText(label, x + 20, top + 31, font, ink);
    }

    private static void DrawVeil(SKCanvas canvas, float top, float bottom, int width)
    {
        using var paint = new SKPaint { Color = Scrim.WithAlpha(0xA0) };
        canvas.DrawRect(0, top, width, bottom - top, paint);
    }

    private static void DrawPoppins(SKCanvas canvas, string text, float x, float y, float size, SKColor color, bool semi)
    {
        using var font  = PoppinsFont(size, semi);
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawText(text, x, y, font, paint);
    }

    /// <summary>Achica hasta que entra. En el piso, si aún sobra, corta con "…".</summary>
    private static (List<string> Lines, float Size) FitPoppins(
        string text, float maxSize, float minSize, float maxWidth, int maxLines, bool semi)
    {
        for (var size = maxSize; ; size -= 2)
        {
            var last = size - 2 < minSize;
            using var font = PoppinsFont(size, semi);
            var lines = new List<string>();
            var current = "";
            foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var test = current.Length == 0 ? word : $"{current} {word}";
                if (current.Length == 0 || font.MeasureText(test) <= maxWidth) current = test;
                else { lines.Add(current); current = word; }
            }
            lines.Add(current);
            if (lines.Count <= maxLines && lines.All(l => font.MeasureText(l) <= maxWidth)) return (lines, size);
            if (!last) continue;
            lines = lines.Take(maxLines).ToList();
            lines[^1] = lines[^1].TrimEnd(' ', ',', ';', ':') + "…";
            return (lines, size);
        }
    }

    private static SKFont PoppinsFont(float size, bool semi) =>
        (semi ? PoppinsSemi.Value : PoppinsBold.Value) is { } face
            ? new SKFont(face, size)
            : CreateFont(size, bold: !semi, display: false);
}
