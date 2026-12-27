using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnimeIndex.Scraper.Infrastructure.Instagram;

public record CompetitorReel(DateTimeOffset At, long Views, long Comments, string Permalink, string Caption);

public record CompetitorAccount(string Username, long Followers, IReadOnlyList<CompetitorReel> Reels);

/// <summary>
/// Lee los reels públicos de otras cuentas profesionales con Business Discovery,
/// la vía oficial de Meta (mismo token que insights, sin permisos extra).
///
/// Da views, comentarios y seguidores. No da compartidos, guardados ni retención.
/// Las views suman las pagas y las de Facebook, y un reel en colaboración solo
/// aparece en la cuenta que lo creó.
///
/// El repo es público y sus logs también: esta clase no loguea, y los errores que
/// devuelve no nombran la cuenta (el mensaje de Meta sí la nombra).
/// </summary>
public partial class CompetitorWatchService(IHttpClientFactory httpClientFactory, InstagramSettings settings)
{
    // 50 por página: alcanza para una cuenta de 10 publicaciones por día.
    private const int MaxPages = 8;

    /// <summary>
    /// Cuentas separadas por coma, espacio o salto de línea, con o sin arroba.
    /// El nombre va dentro de la consulta, así que lo que no es un usuario se rechaza.
    /// </summary>
    public static IReadOnlyList<string> ParseUsernames(string? raw)
    {
        var names = (raw ?? "")
            .Split([',', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(n => n.TrimStart('@').ToLowerInvariant())
            .Distinct()
            .ToList();

        var invalid = names.Count(n => !UsernameRegex().IsMatch(n));
        return invalid == 0
            ? names
            : throw new ArgumentException($"La lista de cuentas tiene {invalid} nombre(s) inválido(s)");
    }

    /// <summary>Reels publicados desde <paramref name="since"/>, o el motivo por el que no se pudo leer.</summary>
    public async Task<(CompetitorAccount? Account, string? Error)> FetchAsync(
        string username, DateTimeOffset since, CancellationToken ct = default)
    {
        var reels = new List<CompetitorReel>();
        long followers = 0;
        string? cursor = null;

        try
        {
            for (var page = 0; page < MaxPages; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(username, cursor));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.AccessToken);
                using var resp = await httpClientFactory.CreateClient("instagram-graph").SendAsync(request, ct);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));

                if (!resp.IsSuccessStatusCode || !doc.RootElement.TryGetProperty("business_discovery", out var found))
                    return (null, DescribeError((int)resp.StatusCode, doc.RootElement));

                followers = Long(found, "followers_count") ?? 0;
                if (!found.TryGetProperty("media", out var media) || !media.TryGetProperty("data", out var data)) break;

                var reachedEnd = false;
                foreach (var item in data.EnumerateArray())
                {
                    if (!DateTimeOffset.TryParse(Str(item, "timestamp"), CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var at)) continue;
                    if (at < since) { reachedEnd = true; continue; }
                    if (Str(item, "media_product_type") != "REELS" || Long(item, "view_count") is not { } views) continue;

                    reels.Add(new CompetitorReel(at, views, Long(item, "comments_count") ?? 0,
                        Str(item, "permalink"), Str(item, "caption")));
                }

                cursor = media.TryGetProperty("paging", out var paging) && paging.TryGetProperty("cursors", out var cursors)
                    ? Str(cursors, "after")
                    : null;
                if (reachedEnd || string.IsNullOrEmpty(cursor)) break;
            }
        }
        // InvalidOperationException es lo que tira JsonElement ante un tipo inesperado
        // o un emoji cortado: una cuenta rara no puede dejar sin informe a las demás.
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return (null, "Meta no respondió bien");
        }

        return (new CompetitorAccount(username, followers, reels), null);
    }

    private string BuildUrl(string username, string? cursor)
    {
        var after = string.IsNullOrEmpty(cursor) ? "" : $".after({cursor})";
        var fields = $"business_discovery.username({username}){{followers_count,media{after}.limit(50)"
                   + "{timestamp,media_product_type,view_count,comments_count,caption,permalink}}";
        return $"https://graph.facebook.com/{settings.ApiVersion}/{settings.IgUserId}?fields={Uri.EscapeDataString(fields)}";
    }

    private static string DescribeError(int status, JsonElement root)
    {
        var code = root.TryGetProperty("error", out var error) ? Long(error, "code") : null;
        return code switch
        {
            110 => "no existe o no es una cuenta profesional",
            190 => "el token de Instagram venció",
            4 or 17 or 32 => "Meta limitó las consultas",
            _ => $"error {code ?? status} de Meta",
        };
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private static long? Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    [GeneratedRegex(@"^[a-z0-9._]{1,30}$")]
    private static partial Regex UsernameRegex();
}
