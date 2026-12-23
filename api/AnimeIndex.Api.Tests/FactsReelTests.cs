using AnimeIndex.Scraper.Infrastructure.AiRewrite;
using AnimeIndex.Scraper.Infrastructure.Instagram;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace AnimeIndex.Api.Tests;

public class NewsFactsTests
{
    private const string Material =
        "Dandadan Season 3 announced at Jump Festa\nIt premieres in July 2027. An original film follows in 2028.";

    [Theory]
    [InlineData("Temporada 3", true)]
    [InlineData("Julio de 2027", true)]
    [InlineData("Película en 2028", true)]
    [InlineData("Temporada 4", false)]
    [InlineData("Agosto de 2027", false)]
    [InlineData("Julio de 2026", false)]
    [InlineData("Science SARU", true)]
    public void IsGrounded_ChecksNumbersAndMonths(string text, bool expected) =>
        Assert.Equal(expected, NewsFacts.IsGrounded(text, Material));

    [Theory]
    [InlineData("4 de junio de 2027", "劇場版 2027年6月4日(金)公開", true)]
    [InlineData("4 de julio de 2027", "劇場版 2027年6月4日(金)公開", false)]
    [InlineData("Temporada 3", "La tercera temporada ya está en camino", true)]
    [InlineData("Más de 1.200 cines", "Se estrena en 1200 cines", true)]
    [InlineData("4 de junio", "Release date: 2027/06/04", true)]
    public void IsGrounded_UnderstandsOtherWaysOfWritingIt(string text, string material, bool expected) =>
        Assert.Equal(expected, NewsFacts.IsGrounded(text, material));

    [Fact]
    public void Clean_DropsInventedRepeatedAndOversizedFacts()
    {
        var facts = NewsFacts.Clean(
        [
            new("QUÉ ANUNCIARON", "Temporada 3", "Con 24 episodios"),      // detalle inventado: se va solo el detalle
            new("CUÁNDO", "Octubre de 2027"),                              // mes inventado
            new("REPETIDO", "temporada 3"),
            new("ESTUDIO", "Un nombre de estudio demasiado largo para la tarjeta"),
            new("DÓNDE VERLO", "null"),
            new("Y HAY MÁS", "Película en 2028", "Historia original"),
        ], Material);

        Assert.Equal([new("QUÉ ANUNCIARON", "Temporada 3"), new("Y HAY MÁS", "Película en 2028", "Historia original")], facts);
    }

    [Fact]
    public void CardsFor_AddsWhenAndWhereOnlyIfMissing()
    {
        var content = NewsContent.Empty("x") with
        {
            Cuando = "julio de 2027", Donde = "Crunchyroll",
            Datos = [new("CUÁNDO", "Julio de 2027"), new("ESTUDIO", "Science SARU")],
        };
        Assert.Equal(["CUÁNDO", "ESTUDIO", "DÓNDE"], NewsFacts.CardsFor(content).Select(c => c.Etiqueta));
        // Caso real del 23-dic-2026: la fecha salía en dos tarjetas.
        Assert.Single(NewsFacts.CardsFor(NewsContent.Empty("x") with
            { Cuando = "verano 2027", Datos = [new("Fecha de estreno", "Verano de 2027")] }));
        Assert.Empty(NewsFacts.CardsFor(NewsContent.Empty("x")));
        Assert.Equal("LA NOTICIA", NewsFacts.CardsFor(NewsContent.Empty("x") with { Resumen = "Una frase." })[0].Etiqueta);
    }

    [Theory]
    [InlineData("tráiler", "TRÁILER")]
    [InlineData("chisme", "NOTICIAS")]
    [InlineData(null, "NOTICIAS")]
    public void TypeOrDefault_OnlyAcceptsKnownTypes(string? raw, string expected) =>
        Assert.Equal(expected, NewsFacts.TypeOrDefault(raw));
}

public class ReelCaptionTests
{
    private static NewsContent Content(string caption, params string[] tags) =>
        NewsContent.Empty("Titular") with { Caption = caption, Hashtags = tags };

    [Fact]
    public void OpensWithTheNews_AndDropsTheOldFormulas()
    {
        var caption = AnimeNewsPublisherService.BuildCaption(Content("Dandadan vuelve en julio de 2027.\n¿Qué arco querés ver?", "dandadan"));

        Assert.StartsWith("Dandadan vuelve en julio de 2027.", caption);
        foreach (var gone in new[] { "Mandale", "Etiquetá", "Compartilo", "anime gratis", "Link en la bio" })
            Assert.DoesNotContain(gone, caption);
    }

    [Fact]
    public void NeverExceedsFiveHashtags_AndPutsTheTopicFirst()
    {
        var caption = AnimeNewsPublisherService.BuildCaption(
            Content("x", "dandadan", "#jump festa", "sciencesaru", "yukinobutatsu", "momo", "okarun"));
        Assert.EndsWith("#dandadan #jumpfesta #sciencesaru #anime #animelatino", caption);
    }

    [Fact]
    public void ALongBodyNeverCutsTheHashtags()
    {
        var caption = AnimeNewsPublisherService.BuildCaption(Content(new string('a', 4000), "dandadan"), "Música: X — CC BY 4.0");
        Assert.True(caption.Length <= 2200);
        Assert.Contains("#dandadan", caption);
        Assert.EndsWith("CC BY 4.0", caption);
    }
}

public class FactsReelTests
{
    private sealed class NoHttp : IHttpClientFactory { public HttpClient CreateClient(string name) => new(); }

    private static AnimeNewsImageService Images() => new(new NoHttp(), NullLogger<AnimeNewsImageService>.Instance);

    private static NewsContent Content(string hook = "Dandadan vuelve en julio de 2027") =>
        NewsContent.Empty("Dandadan confirma su temporada 3") with
        {
            Hook = hook, Tipo = "TRÁILER", Cuando = "julio de 2027", Resumen = "La serie vuelve con episodios nuevos y una película.",
            Datos = [new("QUÉ ANUNCIARON", "Temporada 3", "Confirmada en la Jump Festa"), new("Y HAY MÁS", "Película en 2028")],
        };

    [Fact]
    public void Format_AlternatesByTheLastBitOfTheId()
    {
        Assert.Equal(ReelFormat.Classic, ReelFormat.For(Guid.Parse("00000000-0000-0000-0000-0000000000a4"), "alternar"));
        Assert.Equal(ReelFormat.Facts, ReelFormat.For(Guid.Parse("00000000-0000-0000-0000-0000000000ab"), "alternar"));
        Assert.Equal(ReelFormat.Facts, ReelFormat.For(Guid.Empty, "Datos"));
        var facts = Enumerable.Range(0, 2000).Count(_ => ReelFormat.For(Guid.NewGuid(), null) == ReelFormat.Facts);
        Assert.InRange(facts, 880, 1120);
    }

    [Theory]
    [InlineData("Dandadan vuelve en julio de 2027")]
    [InlineData("Chainsaw Man")]
    [InlineData("Los diarios de la boticaria estrena su película en diciembre")]
    public void Frame_LeavesTheVideoCleanAndClearsTheHeader(string hook)
    {
        var layers = Images().GenerateFactsReelLayers(Content(hook))!;
        using var frame = SKBitmap.Decode(layers.Frame);

        for (var y = InstagramVideoService.FactsBandTop; y < InstagramVideoService.FactsBandTop + InstagramVideoService.FactsBandHeight; y += 3)
            for (var x = 0; x < 1080; x += 3)
                Assert.Equal(0, frame.GetPixel(x, y).Alpha);

        // Entre el chip (termina en 294) y el título tiene que quedar aire.
        for (var x = 60; x < 1080; x += 2)
            Assert.True(frame.GetPixel(x, 302).Blue < 120 || x > 860, $"el título toca el chip en x={x}");

        // Blanco o cian fuerte = texto. Nada bajo el encabezado de Instagram.
        for (var y = 0; y < 248; y += 2)
            for (var x = 0; x < 1080; x += 2)
                Assert.True(frame.GetPixel(x, y).Blue < 120, $"texto en ({x},{y})");
    }

    [Fact]
    public void Cards_FitTheSafeZone_AndThereIsOnePerFact()
    {
        var layers = Images().GenerateFactsReelLayers(Content())!;
        Assert.Equal(3, layers.Cards.Count);   // los 2 datos + CUÁNDO
        foreach (var png in layers.Cards.Append(layers.Outro))
        {
            using var card = SKBitmap.Decode(png);
            Assert.Equal((1080, InstagramVideoService.CardHeight), (card.Width, card.Height));
            // El texto termina antes del borde derecho de la tarjeta.
            for (var y = 0; y < card.Height; y++)
                for (var x = 1000; x < 1080; x++)
                    Assert.True(card.GetPixel(x, y).Green < 120, $"texto cortado en ({x},{y})");
        }
        Assert.True(InstagramVideoService.CardTop + InstagramVideoService.CardHeight <= 1500);
        Assert.True(InstagramVideoService.CardTop >= InstagramVideoService.FactsBandTop + InstagramVideoService.FactsBandHeight);
    }

    [Fact]
    public void WithoutFacts_ThereAreNoLayers() =>
        Assert.Null(Images().GenerateFactsReelLayers(NewsContent.Empty("Titular")));

    [Fact]
    public void Arguments_CycleTheCardsAndEndOverTheVideo()
    {
        var args = InstagramVideoService.BuildFactsReelArguments(
            "t.mp4", "f.png", ["a.png", "b.png"], "o.png", "out.mp4", seconds: 40.5, startSkip: 3);

        Assert.Contains("-ss 3.0 -i \"t.mp4\" -i \"f.png\" -i \"a.png\" -i \"b.png\" -i \"o.png\"", args);
        Assert.Contains("lt(t,37.0)*gte(mod(t,10.0),5.0)*lt(mod(t,10.0),10.0)", args);
        Assert.Contains("[4:v]overlay=0:1296:enable='gte(t,37.0)'", args);
        Assert.Contains("[0:a]apad", args);      // suena el tráiler
        Assert.DoesNotContain("concat", args);   // sin placa quieta al final
    }
}
