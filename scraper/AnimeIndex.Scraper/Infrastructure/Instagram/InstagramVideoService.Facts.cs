using System.Globalization;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.Instagram;

/// <summary>El reel "con datos": tarjetas que cambian durante el tráiler, sin placa quieta al final.</summary>
public partial class InstagramVideoService
{
    //   250 – 494   chip, logo y título (2 líneas)
    //   520 – 1280  tráiler, sin nada encima
    //   1296 – 1480 tarjeta de datos
    public const int FactsBandTop = 520;
    public const int FactsBandHeight = 760;
    public const int CardTop = 1296;
    public const int CardHeight = 184;

    // Un 16:9 a 760 de alto mide 1350: quedan afuera 135 px por lado (10 %), el
    // margen donde los tráilers no ponen texto ni subtítulos.
    private const int FactsBandMaxWidth = 1350;

    // Lo que tarda en leerse la tarjeta más larga (~85 caracteres a 16 por segundo).
    public const double CardSeconds = 5.0;
    public const double OutroSeconds = 3.5;

    public async Task<RenderedReel> GenerateFactsReelAsync(
        string trailerPath, FactsReelLayers layers, double trailerDurationSeconds,
        string? subtitlesPath = null, CancellationToken ct = default)
    {
        var workDir = Path.Join(Path.GetTempPath(), $"ig-reel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            async Task<string> SaveAsync(string name, byte[] png)
            {
                var path = Path.Join(workDir, name);
                await File.WriteAllBytesAsync(path, png, ct);
                return path;
            }

            var framePath = await SaveAsync("frame.png", layers.Frame);
            var cardPaths = new List<string>();
            foreach (var card in layers.Cards) cardPaths.Add(await SaveAsync($"card-{cardPaths.Count}.png", card));
            var outroPath = await SaveAsync("outro.png", layers.Outro);

            var startSkip = TrailerStartSkipFor(trailerDurationSeconds);
            string? subsPath = null;
            if (subtitlesPath is not null)
            {
                subsPath = Path.Join(workDir, "subs.vtt");
                await File.WriteAllTextAsync(subsPath,
                    ShiftVttTimestamps(await File.ReadAllTextAsync(subtitlesPath, ct), -startSkip), ct);
            }

            // Mismo criterio que el reel clásico: el tráiler entero hasta el tope configurado.
            var available = trailerDurationSeconds > startSkip + 4
                ? trailerDurationSeconds - startSkip
                : settings.TrailerClipSeconds;
            var seconds = Math.Round(Math.Min(Math.Min(available, settings.TrailerClipSeconds), 120.0), 1);

            var outputPath = Path.Join(workDir, "reel.mp4");
            await RunFfmpegAsync(BuildFactsReelArguments(
                trailerPath, framePath, cardPaths, outroPath, outputPath, seconds, startSkip, subsPath), ct);

            var bytes = await File.ReadAllBytesAsync(outputPath, ct);
            logger.LogInformation("Generated facts reel: {Seconds}s (skip {Skip}s), {Cards} tarjetas, {Mb:F1} MB",
                seconds, startSkip, cardPaths.Count, bytes.Length / 1024.0 / 1024.0);
            return new RenderedReel(bytes, seconds);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); }
            catch (IOException) { /* best-effort */ }
            catch (UnauthorizedAccessException) { /* best-effort */ }
        }
    }

    /// <summary>
    /// Público para testear sin ffmpeg. Inputs: 0 = tráiler con su audio, 1 = marco,
    /// 2..n+1 = tarjetas, último = cierre. Las imágenes son de un solo cuadro:
    /// overlay repite el último, así que no hace falta -loop.
    /// </summary>
    public static string BuildFactsReelArguments(
        string trailerPath, string framePath, IReadOnlyList<string> cardPaths, string outroPath,
        string outputPath, double seconds, double startSkip = MinStartSkip, string? subtitlesPath = null)
    {
        static string N(double v) => v.ToString("0.0##", CultureInfo.InvariantCulture);
        var total    = N(seconds);
        var outroAt  = N(Math.Max(0, seconds - OutroSeconds));
        var cycle    = N(cardPaths.Count * CardSeconds);
        var subs     = subtitlesPath is null
            ? ""
            : $",subtitles='{EscapeForFilter(subtitlesPath)}':force_style='FontName=Arial,FontSize=16,Bold=1,Outline=2,MarginV=30'";

        var filters = new List<string>
        {
            $"[0:v]fps={Fps},split=2[src][blurbase]",
            $"[blurbase]scale={BlurWidth}:{BlurHeight}:force_original_aspect_ratio=increase,setsar=1," +
            $"crop={BlurWidth}:{BlurHeight},gblur=sigma={BlurSigma}," +
            $"scale={OutWidth}:{OutHeight}:flags=bicubic,tpad=stop_mode=clone:stop_duration={total}[bg]",
            // Alto fijo; lo que pasa de 1080 de ancho se recorta parejo de los dos
            // lados. Un clip vertical no llega a 1080 y entra entero.
            $"[src]scale=w='min({FactsBandMaxWidth},trunc({FactsBandHeight}*a/2)*2)':h=-2,setsar=1," +
            $"crop=w='min(iw,{OutWidth})':h=ih{subs},tpad=stop_mode=clone:stop_duration={total}[band]",
            $"[bg][band]overlay=x='(W-w)/2':y='{FactsBandTop}+({FactsBandHeight}-h)/2'[base]",
            "[base][1:v]overlay=0:0[v0]",
        };

        for (var i = 0; i < cardPaths.Count; i++)
        {
            var from = N(i * CardSeconds);
            var to   = N((i + 1) * CardSeconds);
            // Entra deslizándose 0,2 s; la primera ya está puesta en el cuadro 0.
            filters.Add(
                $"[v{i}][{i + 2}:v]overlay=" +
                $"x='if(gt(t,1)*lt(mod(t,{cycle})-{from},0.2),-60+300*(mod(t,{cycle})-{from}),0)':y={CardTop}:" +
                $"enable='lt(t,{outroAt})*gte(mod(t,{cycle}),{from})*lt(mod(t,{cycle}),{to})'[v{i + 1}]");
        }
        filters.Add($"[v{cardPaths.Count}][{cardPaths.Count + 2}:v]overlay=0:{CardTop}:enable='gte(t,{outroAt})'," +
                    $"trim=duration={total},setpts=PTS-STARTPTS,format=yuv420p[v]");
        filters.Add($"[0:a]apad,atrim=0:{total}," +
                    $"afade=t=out:st={N(Math.Max(0, seconds - TrailerAudioFadeOut))}:d={N(TrailerAudioFadeOut)}," +
                    "loudnorm=I=-16:TP=-1.5:LRA=11[a]");

        var images = string.Join(' ', cardPaths.Prepend(framePath).Append(outroPath).Select(p => $"-i \"{p}\""));
        return string.Join(' ',
            $"-y -ss {N(startSkip)} -i \"{trailerPath}\" {images}",
            $"-filter_complex \"{string.Join(';', filters)}\"",
            $"-map [v] -map [a] -t {total} -r {Fps}",
            "-c:v libx264 -profile:v high -preset fast -flags +cgop -g 60 -sc_threshold 0",
            "-b:v 6M -maxrate 8M -bufsize 12M -c:a aac -b:a 128k -ar 44100 -movflags +faststart",
            $"\"{outputPath}\"");
    }
}
