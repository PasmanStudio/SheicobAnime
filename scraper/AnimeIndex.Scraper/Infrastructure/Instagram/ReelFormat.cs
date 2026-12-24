namespace AnimeIndex.Scraper.Infrastructure.Instagram;

/// <summary>
/// El diseño del reel de tráiler. Con "alternar", cada noticia cae en uno u otro
/// según el último bit de su id: es al azar y se puede reconstruir después desde
/// la base, sin guardar nada (dígito hexadecimal final par = clásico).
/// </summary>
public static class ReelFormat
{
    public const string Classic = "clasico";
    public const string Facts = "datos";
    public const string Alternate = "alternar";

    public static string For(Guid id, string? setting) => setting?.Trim().ToLowerInvariant() switch
    {
        Classic => Classic,
        Facts => Facts,
        _ => (id.ToByteArray()[15] & 1) == 0 ? Classic : Facts,
    };
}
