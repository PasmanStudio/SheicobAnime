using AnimeIndex.Scraper.Infrastructure.YouTube;

namespace AnimeIndex.Api.Tests;

/// <summary>
/// La imagen no se va de tema: cada tramo usa sus fuentes, la historia de un videoclip se
/// guarda para cuando se cuenta, y el relleno nunca muestra a otro personaje ni otra temporada.
/// </summary>
public class YouTubeFocusTests
{
    private static CatalogShot Shot(string source, int n, params string[] chars) => new()
    {
        Id = SeriesCatalog.ShotId(source, n), Source = source, Start = n * 3, Length = 2.5, Still = "x.jpg",
        Moment = source.Sum(c => c) * 1000 + n, Desc = "Plano de la ciudad", Chars = [.. chars], Usable = true,
    };

    private static SeriesCatalog Catalog() => new()
    {
        Series = "Serie",
        Cast = [new() { Name = "Weak Kingsley", Aliases = ["King"] }, new() { Name = "Avida Yang" }, new() { Name = "David Martinez" }],
        Sources =
        [
            new() { Id = "s1-trailer", Kind = "trailer", Season = 1 }, new() { Id = "s2-trailer", Kind = "trailer", Season = 2 },
            new() { Id = "mv-watson", Kind = "mv", Season = 2 }, new() { Id = "game-launch", Kind = "game" },
        ],
        Shots =
        [
            .. Enumerable.Range(0, 10).Select(i => Shot("s1-trailer", i, "David Martinez")),
            .. Enumerable.Range(10, 4).Select(i => Shot("s1-trailer", i)),
            Shot("s2-trailer", 0, "Weak Kingsley"), Shot("s2-trailer", 1), Shot("s2-trailer", 2, "David Martinez", "Weak Kingsley"),
            .. Enumerable.Range(0, 10).Select(i => Shot("mv-watson", i, "Avida Yang")),
            .. Enumerable.Range(0, 4).Select(i => Shot("game-launch", i)),
        ],
    };

    /// <summary>Escenas 1-2: intro; 3-6: la historia; 7: opinión sobre la historia; 8: el juego.</summary>
    private static VideoPlan Plan() => new()
    {
        Scenes = new[]
        {
            "Una serie que nos dejó con el corazón en la mano.", "La ciudad tiene más historias que contar.",
            "La encuentra en una actuación de jazz esa misma noche fría.", "Aún ensangrentado por el trabajo le ofrece la rosa.",
            "Y se desmaya frente a ella en medio del escenario lleno.", "Ese momento marca el fin de su relación para siempre.",
            "Este videoclip es una joya narrativa.", "Las ventas del videojuego se dispararon.",
        }.Select(n => new VideoScene { Narration = n }).ToList(),
        Topics =
        [
            new() { From = 1, To = 2, About = "intro", Sources = ["s1-trailer"], Characters = ["David Martinez"] },
            new() { From = 3, To = 6, About = "historia", Sources = ["mv-watson"], Characters = ["Weak Kingsley", "Avida Yang"], Story = true },
            new() { From = 7, To = 7, About = "opinión", Sources = ["mv-watson"], Characters = ["Weak Kingsley", "Avida Yang"] },
            new() { From = 8, To = 8, About = "juego", Sources = ["game-launch"] },
        ],
    };

    [Fact]
    public void Rank_OtherSeasonAndOtherCharactersAreOffUnlessTheSentenceNamesThem()
    {
        var (plan, catalog) = (Plan(), Catalog());
        var focus = new ShotFocus(plan, catalog);

        Assert.Equal(ShotFocus.OnTopic, focus.Rank(3, catalog.Find("mv-watson-000")!));
        Assert.Equal(ShotFocus.SameCharacters, focus.Rank(3, catalog.Find("s2-trailer-000")!));
        Assert.Equal(ShotFocus.SameWorld, focus.Rank(3, catalog.Find("s2-trailer-001")!));
        Assert.Equal(ShotFocus.Off, focus.Rank(3, catalog.Find("s1-trailer-000")!)); // David
        Assert.Equal(ShotFocus.Off, focus.Rank(3, catalog.Find("s1-trailer-010")!)); // otra temporada, sin nadie
        Assert.Equal(ShotFocus.Off, focus.Rank(3, catalog.Find("game-launch-000")!));
        Assert.Equal(ShotFocus.OnTopic, focus.Rank(7, catalog.Find("game-launch-000")!));
        Assert.Equal(ShotFocus.Off, focus.Rank(7, catalog.Find("s2-trailer-001")!));

        // Al director se le respeta el videojuego fuera de una historia; a otra temporada, nunca.
        Assert.True(focus.Accepts(0, catalog.Find("game-launch-000")!));
        Assert.False(focus.Accepts(3, catalog.Find("game-launch-000")!));
        Assert.False(focus.Accepts(3, catalog.Find("s2-trailer-000")!));
        Assert.False(focus.Accepts(6, catalog.Find("s1-trailer-010")!));

        plan.Scenes[3].Narration = "Lo mismo que le pasó a David Martínez.";
        Assert.Equal(ShotFocus.SameCharacters, new ShotFocus(plan, catalog).Rank(3, catalog.Find("s1-trailer-000")!));
    }

    [Fact]
    public void Story_KeepsItsFootageForWhenItIsTold()
    {
        var (plan, catalog) = (Plan(), Catalog());
        plan.Topics![0].Sources = ["s1-trailer", "mv-watson"];
        var focus = new ShotFocus(plan, catalog, new Dictionary<int, List<string>> { [4] = ["mv-watson-002", "mv-watson-003"] });

        var early = catalog.Shots.Where(s => s.Source == "mv-watson" && focus.Rank(0, s) < ShotFocus.Off).Select(s => s.Id).ToList();
        Assert.InRange(early.Count, 1, 6); // algo se adelanta, la mayoría no
        Assert.DoesNotContain("mv-watson-002", early);
        Assert.All(catalog.Shots.Where(s => s.Source == "mv-watson"), s => Assert.Equal(ShotFocus.OnTopic, focus.Rank(4, s)));
    }

    [Fact]
    public void Apply_ReplacesAnOffTopicShotWithOneOfTheTopic()
    {
        var (plan, catalog) = (Plan(), Catalog());
        var proposal = new Dictionary<int, List<DirectorShot>> { [4] = [new("Aún ensangrentado", "plano: s1-trailer-003")] };
        ShotDirector.Apply(plan, proposal, catalog);

        Assert.All(plan.Scenes.Skip(2).Take(4).SelectMany(s => s.Shots!), s => Assert.StartsWith("plano: mv-watson", s.Show));
    }

    [Fact]
    public void Apply_AStoryShotReturnsOnceWhenTheStoryIsCommented()
    {
        var (plan, catalog) = (Plan(), Catalog());
        var rose = new DirectorShot("Aún ensangrentado", "plano: mv-watson-002");
        ShotDirector.Apply(plan, new Dictionary<int, List<DirectorShot>>
        {
            [4] = [rose], [5] = [rose with { At = "Y se desmaya" }], [7] = [rose with { At = "Este videoclip" }],
        }, catalog);

        Assert.Equal("plano: mv-watson-002", plan.Scenes[3].Shots!.Single().Show);
        Assert.NotEqual("plano: mv-watson-002", plan.Scenes[4].Shots!.Single().Show); // durante la historia no se repite
        Assert.Equal("plano: mv-watson-002", plan.Scenes[6].Shots!.Single().Show);
    }

    [Fact]
    public void Library_AShotComesBackLaterShowingThePartNotSeen()
    {
        var library = new FootageLibrary([new FootagePool("mv", "mv", "mv.mp4", [new(0, 6, "a", 3, 1, "a"), new(10, 2, "b", 11, 2, "b")])]);
        var first = library.PickShot("a", 2)!;
        library.Seen(first, 2);
        library.Now = 20;
        Assert.Null(library.PickAgain(_ => 0, 2, after: 40));
        library.Now = 60;

        var again = library.PickAgain(_ => 0, 2, after: 40)!;
        Assert.True(again.Again);
        Assert.Equal(2, again.Offset);
        Assert.Equal(4, again.Length);
        Assert.Null(library.PickAgain(_ => double.NegativeInfinity, 2, after: 0));
    }

    [Fact]
    public void ParseTopics_DropsUnknownSourcesAndOverlaps()
    {
        var topics = ShotDirector.ParseTopics("""
            {"topics":[{"from":1,"to":4,"about":"a","sources":["s1-trailer","nada"],"characters":["David"],"story":false},
                       {"from":3,"to":99,"about":"b","sources":["nada"],"story":true}]}
            """, Catalog(), 8);
        Assert.Equal(["s1-trailer"], topics[0].Sources);
        Assert.Equal(["David Martinez"], topics[0].Characters);
        Assert.Equal((5, 8), (topics[1].From, topics[1].To));
        Assert.False(topics[1].Story); // sin fuente no hay historia que seguir
    }

    [Fact]
    public void Pops_AreValidatedAndNeverCoverAStory()
    {
        var plan = Plan();
        plan.Scenes[7].Narration = "Superó los veinte millones de copias en Steam y en Netflix.";
        var count = PopPlanner.Apply(plan,
        [
            (8, new() { At = "Steam", Show = "logo: Steam" }), (8, new() { At = "Netflix", Show = "logo: Netflix" }),
            (8, new() { At = "veinte millones", Show = "count: 20.000.000 | copias" }), // un panel no comparte pantalla
            (8, new() { At = "no está", Show = "logo: Sony" }), (4, new() { At = "la rosa", Show = "photo: Rose" }),
            (7, new() { At = "videoclip", Show = "video: x" }), (7, new() { At = "videoclip", Show = "logo: Steam" }),
        ]);
        Assert.Equal(2, count); // «logo: Steam» queda una sola vez, donde aparece primero
        Assert.Equal("logo: Steam", plan.Scenes[6].Pops!.Single().Show);
        Assert.Null(plan.Scenes[3].Pops);
    }

    [Fact]
    public void Pops_StayLongEnoughAndDoNotOverlapTheNext()
    {
        Assert.Equal((10, 12.4), PopPlanner.Window(10, 10, 12, 100));
        var (_, end) = PopPlanner.Window(10, 10, 20, 100);
        Assert.Equal(10 + PopPlanner.MaxSeconds, end);
        Assert.Equal(11.4, PopPlanner.Window(10, 10, 12, 11.5).End, 3);
    }

    [Fact]
    public void Posters_KeepOnlyShotsThatExist_AndReadTheManualFraming()
    {
        var posters = PosterPlanner.Parse("""
            {"posters":[{"shots":["nada"],"text":"x"},{"shots":["mv-watson-001@0.42x1.2","nada"],"kicker":"¿Por qué","text":"la *perdió*?","inset":"nada"}]}
            """, Catalog());
        var poster = Assert.Single(posters);
        Assert.Equal(["mv-watson-001@0.42x1.2"], poster.Shots);
        Assert.Null(poster.Inset);
        Assert.Equal(("mv-watson-001", 0.42f, 1.2f), ThumbnailPlanner.ParseShot(poster.Shots[0]));
        Assert.Equal(("mv-watson-001", null, 1f), ThumbnailPlanner.ParseShot("mv-watson-001"));

        // El encuadre sigue a la cara sin salirse de la imagen.
        Assert.Equal(0, ThumbnailPoster.FocusSource(1920, 1080, 640, 720, 0.05f).Left);
        Assert.Equal(1920, ThumbnailPoster.FocusSource(1920, 1080, 640, 720, 0.98f).Right, 1f);
    }

    [Fact]
    public void Poster_TextIsReadableInTheFeedAndClearOfTheDuration()
    {
        var path = Path.Combine(Path.GetTempPath(), $"poster-{Guid.NewGuid():N}.jpg");
        try
        {
            using var frame = new SkiaSharp.SKBitmap(1920, 1080);
            foreach (var images in new[] { 1, 2 })
            {
                var report = ThumbnailPoster.Render(new PosterSpec(Enumerable.Repeat(new ThumbnailImage(frame), images).ToList(),
                    "¿Por qué King", "la *perdió*?", "lo que la serie no muestra", new ThumbnailImage(frame)), path);
                Assert.True(report.Ok, string.Join("; ", report.Warnings));
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Music_ChangesWhereTheStoryStartsAndEnds()
    {
        var plan = Plan();
        Assert.Equal([60, 120, 75], VideoRenderService.MusicSections(plan, Enumerable.Repeat(30.0, 8).ToList(), 255)!);
        plan.Topics = null;
        Assert.Null(VideoRenderService.MusicSections(plan, [30], 45));
    }
}
