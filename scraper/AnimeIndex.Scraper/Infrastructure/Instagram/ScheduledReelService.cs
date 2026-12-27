using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnimeIndex.Scraper.Infrastructure.Instagram;

/// <summary>Un reel hecho a mano que sale en una fecha fija. Ver <c>instagram/programados.json</c>.</summary>
/// <param name="Sha256">Huella del video aprobado: si el archivo no es ese, no se publica.</param>
public sealed record ScheduledReel(DateOnly Fecha, string Archivo, string Sha256, string Texto);

/// <summary>
/// Publica los reels programados ("Un día como hoy") por la API oficial.
///
/// El workflow corre varias veces por día porque el cron de GitHub llega horas
/// tarde, así que repetir tiene que ser inofensivo: antes de publicar se fija si
/// ese texto ya está en la cuenta, y si no puede averiguarlo no publica.
/// </summary>
public partial class ScheduledReelService(MetaGraphApiClient api)
{
    /// <summary>Antes de esta hora de Argentina no se publica, aunque ya sea el día.</summary>
    public const int FirstHour = 12;

    private static readonly TimeSpan Argentina = TimeSpan.FromHours(-3);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static IReadOnlyList<ScheduledReel> Load(string json)
    {
        var reels = JsonSerializer.Deserialize<List<ScheduledReel>>(json, JsonOptions) ?? [];

        foreach (var reel in reels)
        {
            if (reel.Archivo is null || !FileNameRegex().IsMatch(reel.Archivo))
                throw new FormatException($"{reel.Fecha:yyyy-MM-dd}: nombre de archivo inválido");
            if (reel.Sha256 is null || !Sha256Regex().IsMatch(reel.Sha256))
                throw new FormatException($"{reel.Archivo}: falta la huella SHA-256 del video");
            // Límites de Instagram: 2.200 caracteres y 5 hashtags.
            if (string.IsNullOrWhiteSpace(reel.Texto) || reel.Texto.Length > 2200)
                throw new FormatException($"{reel.Archivo}: el texto está vacío o pasa los 2.200 caracteres");
            if (reel.Texto.Count(c => c == '#') > 5)
                throw new FormatException($"{reel.Archivo}: más de 5 hashtags");
            // Meta puede devolver las menciones cambiadas, y ese texto es la barrera
            // que evita publicar dos veces.
            if (reel.Texto.Contains('@'))
                throw new FormatException($"{reel.Archivo}: el texto no puede tener menciones con @");
        }

        return reels.GroupBy(r => r.Fecha).FirstOrDefault(g => g.Count() > 1) is { } repeated
            ? throw new FormatException($"Hay más de un reel para el {repeated.Key:yyyy-MM-dd}")
            : reels;
    }

    /// <summary>El reel que toca ahora, o null si hoy no hay o todavía es temprano.</summary>
    public static ScheduledReel? DueAt(IEnumerable<ScheduledReel> reels, DateTimeOffset now)
    {
        var local = now.ToOffset(Argentina);
        return local.Hour < FirstHour
            ? null
            : reels.FirstOrDefault(r => r.Fecha == DateOnly.FromDateTime(local.DateTime));
    }

    /// <summary>
    /// Publica el reel, o lo ensaya: el ensayo hace exactamente lo mismo salvo el
    /// último paso (el contenedor sin publicar vence a las 24 h). Devuelve qué pasó.
    /// </summary>
    /// <param name="video">Null si el archivo ya no está: solo es válido si el reel ya salió.</param>
    /// <param name="upload">Sube el video a donde Meta lo pueda buscar. Por defecto, Cloudinary.</param>
    public async Task<string> RunAsync(
        ScheduledReel reel, byte[]? video, DateTimeOffset now, bool rehearsal,
        Func<byte[], string, CancellationToken, Task<string>>? upload = null, CancellationToken ct = default)
    {
        if (await api.FindByCaptionAsync(reel.Texto, now.AddDays(-2), ct) is not null) return "ya estaba publicado";

        if (video is null) throw new InvalidOperationException($"Falta el video {reel.Archivo}");
        if (!Convert.ToHexString(SHA256.HashData(video)).Equals(reel.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{reel.Archivo} no es el video aprobado: la huella no coincide");

        try
        {
            // Nombre imposible de adivinar: mientras Meta lo baja, el video es público.
            var url = await (upload ?? api.UploadVideoAsync)(video, $"{Guid.NewGuid():N}.mp4", ct);
            var container = await api.CreateReelContainerAsync(url, reel.Texto, ct: ct);
            await api.WaitForContainerReadyAsync(container, ct, TimeSpan.FromMinutes(5));

            if (!rehearsal) return $"publicado → {await api.PublishOnceAsync(container, ct)}";

            return "ensayo OK, no se publicó · derechos de autor: " + await api.HasCopyrightMatchesAsync(container, ct) switch
            {
                true => "Meta ENCONTRÓ coincidencias",
                false => "sin coincidencias",
                null => "Meta no contestó",
            };
        }
        finally
        {
            await api.PurgeUploadedAsync(CancellationToken.None);
        }
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}-[a-z0-9-]+\.mp4$")]
    private static partial Regex FileNameRegex();

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Regex();
}
