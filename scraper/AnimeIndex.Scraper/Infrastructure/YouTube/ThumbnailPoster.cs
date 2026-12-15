using SkiaSharp;

namespace AnimeIndex.Scraper.Infrastructure.YouTube;

/// <summary>Una imagen de la miniatura y dónde está lo importante (0..1 del ancho; el centro de la cara).</summary>
public sealed record ThumbnailImage(SKBitmap Image, float FocusX = 0.5f, float Zoom = 1);

/// <summary>
/// Miniatura estilo afiche. Con una imagen principal: ocupa la derecha y se funde con un
/// fondo de rayos; el texto va a la izquierda. Con dos: enfrentadas, partidas por una
/// diagonal, y el texto abajo a todo el ancho.
/// </summary>
/// <param name="Kicker">Línea chica de arriba, blanca ("KING").</param>
/// <param name="Text">El gancho, enorme; la palabra entre asteriscos va en amarillo.</param>
/// <param name="Ribbon">Cinta roja inclinada ("LO QUE LA SERIE NO MUESTRA").</param>
/// <param name="Inset">La prueba: foto chica inclinada con un círculo rojo.</param>
/// <param name="Accent">Color del fondo y del resplandor.</param>
public sealed record PosterSpec(IReadOnlyList<ThumbnailImage> Images, string? Kicker, string? Text, string? Ribbon,
    ThumbnailImage? Inset = null, SKColor? Accent = null);

/// <summary>
/// El estilo de miniatura de los canales de anime en español que más se ven (referencias del
/// 15-dic-2026): cara grande y expresiva de un plano REAL, dos o tres palabras enormes con
/// contorno y resplandor, una cinta roja y una imagen "prueba" marcada con un círculo. Nada
/// importante va abajo a la derecha: ahí YouTube pone la duración.
/// </summary>
public static class ThumbnailPoster
{
    private const int W = ThumbnailRenderer.W, H = ThumbnailRenderer.H;
    private static readonly SKColor Red = new(0xE3, 0x0B, 0x13), Yellow = new(0xFF, 0xC8, 0x1E);
    private static readonly SKSamplingOptions Smooth = new(SKCubicResampler.Mitchell);

    public static ThumbnailReport Render(PosterSpec spec, string output)
    {
        using var surface = SKSurface.Create(new SKImageInfo(W, H));
        var canvas = surface.Canvas;
        var accent = spec.Accent ?? new SKColor(0xB0, 0x0A, 0x1E);
        var duel = spec.Images.Count > 1;
        Rays(canvas, accent);
        if (duel) Duel(canvas, spec.Images[0], spec.Images[1]);
        else if (spec.Images.Count == 1) Hero(canvas, spec.Images[0]);

        var warnings = new List<string>();
        float smallest = float.MaxValue, size = 0;
        var bounds = SKRect.Empty;
        void Track((SKRect Bounds, float Size) t)
        {
            bounds = bounds.IsEmpty ? t.Bounds : SKRect.Union(bounds, t.Bounds);
            smallest = Math.Min(smallest, t.Size);
            size = Math.Max(size, t.Size);
        }
        if (duel)
        {
            if (spec.Inset is { } proof) Inset(canvas, proof, SKRect.Create(W / 2f - 130, 40, 260, 170), 4);
            if (spec.Kicker is { Length: > 0 } top) Ribbon(canvas, top, SKRect.Create(34, 30, 470, 84), -2);
            if (spec.Text is { Length: > 0 } hook) Track(Line(canvas, hook, SKRect.Create(40, H - 208, W * 0.86f, 178), center: false));
        }
        else
        {
            var x = 44f;
            var wide = W * 0.47f;
            if (spec.Kicker is { Length: > 0 } top) Line(canvas, top, SKRect.Create(x, 34, wide, 112), center: true);
            if (spec.Text is { Length: > 0 } hook)
            {
                var lines = ThumbnailRenderer.Layout(hook).Lines;
                var area = SKRect.Create(x, spec.Kicker is null ? 40 : 160, wide, spec.Ribbon is null ? 470 : spec.Kicker is null ? 440 : 330);
                var each = area.Height / lines.Count;
                for (var i = 0; i < lines.Count; i++)
                    Track(Line(canvas, string.Join(' ', lines[i].Select(w => w.Highlight ? $"*{w.Word}*" : w.Word)),
                        SKRect.Create(area.Left, area.Top + i * each, area.Width, each), center: true));
            }
            if (spec.Ribbon is { Length: > 0 } tape) Ribbon(canvas, tape, SKRect.Create(22, 528, wide + 60, 116), -2.5f);
            if (spec.Inset is { } proof) Inset(canvas, proof, SKRect.Create(W * 0.79f, 418, 236, 156), 5);
        }

        if (spec.Text is { Length: > 0 } text)
        {
            if (text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 5) warnings.Add("el gancho tiene más de 5 palabras");
            var cap = smallest * 0.73f * ThumbnailRenderer.FeedWidth / W;
            if (cap < ThumbnailRenderer.MinFeedCapHeight) warnings.Add($"el texto no se lee en el feed ({cap:F1} px)");
            if (bounds.IntersectsWith(new SKRect(W * 0.88f, H * 0.86f, W, H))) warnings.Add("el texto pisa la duración del video");
        }
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 92);
        using var file = File.Create(output);
        data.SaveTo(file);
        return new ThumbnailReport(bounds, size, size * 0.73f * ThumbnailRenderer.FeedWidth / W, warnings);
    }

    /// <summary>Recorte de <paramref name="w"/>×<paramref name="h"/> con el foco en <paramref name="at"/> (0..1 del ancho), sin salirse de la imagen. Público para tests.</summary>
    public static SKRect FocusSource(int srcW, int srcH, float w, float h, float focusX, float zoom = 1, float at = 0.5f)
    {
        var scale = Math.Max(w / srcW, h / srcH) * zoom;
        float cw = w / scale, ch = h / scale;
        return SKRect.Create(Math.Clamp(srcW * focusX - cw * at, 0, srcW - cw), (srcH - ch) * 0.35f, cw, ch);
    }

    // ── Fondo e imágenes ─────────────────────────────────────────────────────

    private static void Rays(SKCanvas canvas, SKColor accent)
    {
        var center = new SKPoint(W * 0.30f, H * 0.46f);
        using var glow = new SKPaint
        {
            Shader = SKShader.CreateRadialGradient(center, W * 0.62f, [Mix(accent, SKColors.White, 0.06f), Mix(accent, SKColors.Black, 0.82f)], SKShaderTileMode.Clamp),
        };
        canvas.DrawRect(0, 0, W, H, glow);
        using var ray = new SKPaint { Color = new SKColor(0, 0, 0, 62), IsAntialias = true };
        for (var i = 0; i < 18; i++)
        {
            using var path = new SKPath();
            var (a, b) = (i * Math.PI / 9, (i + 0.5) * Math.PI / 9);
            path.MoveTo(center);
            path.LineTo(center.X + (float)Math.Cos(a) * W * 1.5f, center.Y + (float)Math.Sin(a) * W * 1.5f);
            path.LineTo(center.X + (float)Math.Cos(b) * W * 1.5f, center.Y + (float)Math.Sin(b) * W * 1.5f);
            path.Close();
            canvas.DrawPath(path, ray);
        }
    }

    /// <summary>Más contraste y saturación: un plano oscuro se apaga en el feed.</summary>
    private static SKColorFilter Punch()
    {
        const float s = 1.32f, c = 1.16f, o = 0.02f;
        float r = 0.213f * (1 - s), g = 0.715f * (1 - s), b = 0.072f * (1 - s);
        return SKColorFilter.CreateColorMatrix(
        [
            c * (r + s), c * g, c * b, 0, o, c * r, c * (g + s), c * b, 0, o, c * r, c * g, c * (b + s), 0, o, 0, 0, 0, 1, 0,
        ]);
    }

    private static void Hero(SKCanvas canvas, ThumbnailImage hero)
    {
        var rect = new SKRect(W * 0.40f, 0, W, H);
        using var image = SKImage.FromBitmap(hero.Image);
        using var layer = new SKPaint();
        canvas.SaveLayer(rect, layer);
        using var paint = new SKPaint { ColorFilter = Punch() };
        canvas.DrawImage(image, FocusSource(hero.Image.Width, hero.Image.Height, rect.Width, rect.Height, hero.FocusX, hero.Zoom, at: 0.56f), rect, Smooth, paint);
        using var fade = new SKPaint
        {
            BlendMode = SKBlendMode.DstIn,
            Shader = SKShader.CreateLinearGradient(new SKPoint(rect.Left, 0), new SKPoint(rect.Left + W * 0.20f, 0),
                [SKColors.Transparent, SKColors.Black], SKShaderTileMode.Clamp),
        };
        canvas.DrawRect(rect, fade);
        canvas.Restore();
    }

    private static void Duel(SKCanvas canvas, ThumbnailImage left, ThumbnailImage right)
    {
        using var paint = new SKPaint { ColorFilter = Punch() };
        const float slant = 46;
        foreach (var (img, isLeft) in new[] { (left, true), (right, false) })
        {
            using var side = new SKPath();
            side.MoveTo(isLeft ? 0 : W, 0);
            side.LineTo(W / 2f + slant, 0);
            side.LineTo(W / 2f - slant, H);
            side.LineTo(isLeft ? 0 : W, H);
            side.Close();
            canvas.Save();
            canvas.ClipPath(side, antialias: true);
            var rect = isLeft ? new SKRect(0, 0, W / 2f + slant, H) : new SKRect(W / 2f - slant, 0, W, H);
            using var image = SKImage.FromBitmap(img.Image);
            canvas.DrawImage(image, FocusSource(img.Image.Width, img.Image.Height, rect.Width, rect.Height, img.FocusX, img.Zoom), rect, Smooth, paint);
            canvas.Restore();
        }
        using var line = new SKPaint { Color = SKColors.White, StrokeWidth = 8, IsAntialias = true };
        canvas.DrawLine(W / 2f + slant, 0, W / 2f - slant, H, line);
        using var floor = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(new SKPoint(0, H * 0.52f), new SKPoint(0, H), [SKColors.Transparent, new SKColor(40, 0, 4, 245)], SKShaderTileMode.Clamp),
        };
        canvas.DrawRect(0, H * 0.5f, W, H * 0.5f, floor);
    }

    private static void Inset(SKCanvas canvas, ThumbnailImage proof, SKRect rect, float degrees)
    {
        canvas.Save();
        canvas.RotateDegrees(degrees, rect.MidX, rect.MidY);
        var frame = SKRect.Inflate(rect, 9, 9);
        using var shadow = new SKPaint { ImageFilter = SKImageFilter.CreateDropShadowOnly(0, 10, 16, 16, new SKColor(0, 0, 0, 230)) };
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawRect(frame, shadow);
        canvas.DrawRect(frame, white);
        using var image = SKImage.FromBitmap(proof.Image);
        using var paint = new SKPaint { ColorFilter = Punch() };
        canvas.DrawImage(image, FocusSource(proof.Image.Width, proof.Image.Height, rect.Width, rect.Height, proof.FocusX, 1.35f * proof.Zoom), rect, Smooth, paint);
        using var ring = new SKPaint { Color = Red, Style = SKPaintStyle.Stroke, StrokeWidth = 11, IsAntialias = true };
        canvas.DrawOval(SKRect.Inflate(rect, -rect.Width * 0.14f, -rect.Height * 0.10f), ring);
        canvas.Restore();
    }

    // ── Texto ────────────────────────────────────────────────────────────────

    /// <summary>Una línea lo más grande que entre. Las palabras entre asteriscos van en amarillo con resplandor.</summary>
    private static (SKRect Bounds, float Size) Line(SKCanvas canvas, string text, SKRect area, bool center)
    {
        var words = text.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => (Word: w.Replace("*", ""), Hot: w.Contains('*'))).ToList();
        using var font = new SKFont(ThumbnailRenderer.Face, 300) { Edging = SKFontEdging.Antialias };
        float Width() => font.MeasureText(string.Join(' ', words.Select(w => w.Word)));
        // Entra en el ancho y en el alto, dejando lugar para la tilde de arriba.
        font.Size = Math.Min(300 * area.Width / Width(), area.Height / 1.02f);
        var cap = font.Size * 0.73f;
        var total = Width();
        var x = center ? area.Left + (area.Width - total) / 2 : area.Left;
        var y = area.MidY + cap * 0.56f;
        var bounds = SKRect.Create(x, y - cap, total, cap);
        using var stroke = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = font.Size * 0.15f, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true };
        foreach (var (word, hot) in words)
        {
            var (a, b) = hot ? (new SKColor(0xFF, 0xEE, 0x6A), new SKColor(0xFF, 0xA8, 0x00)) : (SKColors.White, new SKColor(0xD8, 0xDC, 0xE6));
            using var glow = new SKPaint
            {
                Color = hot ? new SKColor(0xFF, 0x6A, 0x00, 220) : new SKColor(0, 0, 0, 230), Style = SKPaintStyle.Stroke, StrokeWidth = font.Size * 0.20f,
                StrokeJoin = SKStrokeJoin.Round, IsAntialias = true, ImageFilter = SKImageFilter.CreateBlur(font.Size * 0.07f, font.Size * 0.07f),
            };
            using var fill = new SKPaint { IsAntialias = true, Shader = SKShader.CreateLinearGradient(new SKPoint(0, y - cap), new SKPoint(0, y), [a, b], SKShaderTileMode.Clamp) };
            canvas.DrawText(word, x, y, font, glow);
            canvas.DrawText(word, x + font.Size * 0.02f, y + font.Size * 0.035f, font, stroke);
            canvas.DrawText(word, x, y, font, stroke);
            canvas.DrawText(word, x, y, font, fill);
            x += font.MeasureText(word + " ");
        }
        return (bounds, font.Size);
    }

    private static void Ribbon(SKCanvas canvas, string text, SKRect rect, float degrees)
    {
        canvas.Save();
        canvas.RotateDegrees(degrees, rect.MidX, rect.MidY);
        using var shadow = new SKPaint { ImageFilter = SKImageFilter.CreateDropShadowOnly(0, 8, 10, 10, new SKColor(0, 0, 0, 220)) };
        using var band = new SKPaint { Color = Red, IsAntialias = true };
        using var shape = new SKPath();
        shape.MoveTo(rect.Left + 10, rect.Top);
        shape.LineTo(rect.Right, rect.Top);
        shape.LineTo(rect.Right - 14, rect.Bottom);
        shape.LineTo(rect.Left, rect.Bottom);
        shape.Close();
        canvas.DrawPath(shape, shadow);
        canvas.DrawPath(shape, band);
        Line(canvas, text, SKRect.Inflate(rect, -30, -10), center: true);
        canvas.Restore();
    }

    private static SKColor Mix(SKColor a, SKColor b, float t) =>
        new((byte)(a.Red + (b.Red - a.Red) * t), (byte)(a.Green + (b.Green - a.Green) * t), (byte)(a.Blue + (b.Blue - a.Blue) * t));
}
