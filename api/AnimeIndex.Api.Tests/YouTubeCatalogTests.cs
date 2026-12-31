using AnimeIndex.Scraper.Infrastructure.YouTube;

namespace AnimeIndex.Api.Tests;

/// <summary>Catálogo de planos por serie y director de tomas: lo que no hace red.</summary>
public class YouTubeCatalogTests
{
    private static SeriesCatalog Catalog() => new()
    {
        Series = "Cyberpunk: Edgerunners",
        Cast = [new() { Name = "David Martinez" }, new() { Name = "Lucy" }, new() { Name = "Weak Kingsley" }],
        Sources =
        [
            new() { Id = "s1-trailer", Kind = "trailer", Season = 1, Label = "Tráiler T1" },
            new() { Id = "mv-watson", Kind = "mv", Season = 2, Label = "Videoclip" },
        ],
        Shots =
        [
            Shot("s1-trailer-003", "s1-trailer", 1, "David corre por un pasillo con la campera amarilla", ["David Martinez"]),
            Shot("s1-trailer-007", "s1-trailer", 2, "Lucy mira la luna desde un tren", ["Lucy"]),
            Shot("s1-trailer-009", "s1-trailer", 3, "logo de Netflix", [], usable: false),
            Shot("s1-trailer-012", "s1-trailer", 4, "David en primer plano, sangrando", ["David Martinez"]),
            Shot("mv-watson-001", "mv-watson", 5, "Weak le regala una rosa a Avida", ["Weak Kingsley"]),
            Shot("mv-watson-002", "mv-watson", 4, "el mismo plano de David, recortado", ["David Martinez"]), // mismo momento que s1-trailer-012
            new() { Id = "mv-watson-003", Source = "mv-watson", Moment = 6 }, // sin describir
        ],
    };

    private static CatalogShot Shot(string id, string source, int moment, string desc, List<string> chars, bool usable = true) =>
        new() { Id = id, Source = source, Moment = moment, Desc = desc, Chars = chars, Usable = usable, Length = 2 };

    private static VideoPlan Plan(params string[] narrations) => new()
    {
        Title = "Prueba",
        Scenes = narrations.Select(n => new VideoScene { Narration = n }).ToList(),
    };

    // ── Catálogo ───────────────────────────────────────────────────────────

    [Fact]
    public void Slug_AndShotIds_AreFileSafe()
    {
        Assert.Equal("cyberpunk-edgerunners", SeriesCatalog.Slug("Cyberpunk: Edgerunners"));
        Assert.Equal("sousou-no-frieren", SeriesCatalog.Slug("Sousou no Frieren"));
        Assert.Equal("s1-trailer-012", SeriesCatalog.ShotId("s1-trailer", 12));
    }

    [Fact]
    public void Segments_KeepMarginsAndDropFlashes()
    {
        var segments = SeriesCatalogService.Segments([0, 2.0, 2.4, 5.0], 0.6).ToList();
        Assert.Equal(2, segments.Count); // 2.0→2.4 es un destello
        Assert.Equal((0.15, 1.85, 0), (Math.Round(segments[0].Start, 2), Math.Round(segments[0].End, 2), segments[0].Cut));
        Assert.Equal(2, segments[1].Cut);
    }

    [Fact]
    public void PendingSheets_GroupByVideo_InChunksOfSix()
    {
        var catalog = new SeriesCatalog
        {
            Shots = Enumerable.Range(0, 14).Select(i => new CatalogShot { Id = $"a-{i:000}", Source = "a" })
                .Concat(Enumerable.Range(0, 3).Select(i => new CatalogShot { Id = $"b-{i:000}", Source = "b" }))
                .Append(new CatalogShot { Id = "b-099", Source = "b", Desc = "ya descripto" })
                .ToList(),
        };
        var sheets = catalog.PendingSheets();
        Assert.Equal([6, 6, 2, 3], sheets.Select(s => s.Count));
        Assert.All(sheets, s => Assert.Single(s.Select(x => x.Source).Distinct()));
        Assert.DoesNotContain(sheets.SelectMany(s => s), s => s.Id == "b-099");
    }

    [Fact]
    public void ParseDescriptions_ByNumber_TolerantToShapes()
    {
        const string json = """
            ```json
            {"shots":[
              {"n":2,"desc":"Lucy en el tren","chars":"Lucy, David","place":"tren","mood":"triste","text":null,"usable":true},
              {"n":1,"desc":"logo del estudio","chars":[],"usable":"no"},
              {"n":9,"desc":"fuera de la hoja"},
              {"n":3,"desc":""}
            ]}
            ```
            """;
        var found = ContactSheet.ParseDescriptions(json, 3);
        Assert.False(found[0]!.Usable);
        Assert.Equal(["Lucy", "David"], found[1]!.Chars);
        Assert.Equal("tren", found[1]!.Place);
        Assert.Null(found[2]); // descripción vacía = sin describir
    }

    [Fact]
    public void ParseDescriptions_AcceptsBareListInOrder()
    {
        var found = ContactSheet.ParseDescriptions("""[{"desc":"uno"},{"desc":"dos","usable":false}]""", 2);
        Assert.Equal("uno", found[0]!.Desc);
        Assert.False(found[1]!.Usable);
    }

    [Fact]
    public void ApplyDescriptions_MapsNamesToTheCast()
    {
        var catalog = Catalog();
        var sheet = new List<CatalogShot> { new() { Id = "x-001", Source = "x" }, new() { Id = "x-002", Source = "x" } };
        var applied = catalog.ApplyDescriptions(sheet,
        [
            new ShotDescription("David y Lucy en la azotea", ["David Martínez", "Lucy", "Kiwi"], "azotea", "ninguno", "-", true),
            null,
        ]);
        Assert.Equal(1, applied);
        Assert.Equal(["David Martinez", "Lucy", "Kiwi"], sheet[0].Chars); // "Kiwi" no está en el elenco: queda igual
        Assert.Null(sheet[0].Mood);
        Assert.Null(sheet[0].Text);
        Assert.Null(sheet[1].Desc);
    }

    [Fact]
    public void PromptText_ListsOnlyUsableDescribedShots()
    {
        var text = Catalog().ToPromptText();
        Assert.Contains("s1-trailer-003 [2.0s] {David Martinez} David corre", text);
        Assert.Contains("## mv-watson: Videoclip (temporada 2)", text);
        Assert.DoesNotContain("s1-trailer-009", text); // logo: no usable
        Assert.DoesNotContain("mv-watson-003", text);  // sin describir
    }

    [Theory]
    [InlineData("ax5YUmkWf_Y\tNetflix\tTrue\t180\tCyberpunk: Edgerunners | Official Trailer | Netflix", "trailer", null)]
    [InlineData("urV5GzXcXsQ\tNetflix\tTrue\t150\tCyberpunk: Edgerunners Season 2 Teaser", "teaser", 2)]
    public void SearchLine_VerifiedChannelBecomesCandidate(string line, string kind, int? season)
    {
        var v = SeriesCatalogService.ParseSearchLine(line);
        Assert.NotNull(v);
        Assert.Equal(kind, v.Kind);
        Assert.Equal(season, v.Season);
    }

    [Theory]
    [InlineData("ax5YUmkWf_Y\tFanEdits\tFalse\t180\tEdgerunners AMV")] // canal sin verificar
    [InlineData("ax5YUmkWf_Y\tNetflix\tTrue\t1500\tEdgerunners full episode")] // demasiado largo
    [InlineData("not-an-id\tNetflix\tTrue\t100\tTrailer")]
    public void SearchLine_RejectsUnofficialOrLong(string line) => Assert.Null(SeriesCatalogService.ParseSearchLine(line));

    [Fact]
    public void AssignIds_AreUniquePerSeasonAndKind()
    {
        var videos = new List<CatalogVideo>
        {
            new() { Kind = "trailer", Season = 1 }, new() { Kind = "trailer", Season = 1 }, new() { Kind = "mv" }, new() { Id = "mv", Kind = "pv" },
        };
        SeriesCatalogService.AssignIds(videos);
        Assert.Equal(["s1-trailer", "s1-trailer-2", "mv-2", "mv"], videos.Select(v => v.Id));
    }

    [Theory]
    [InlineData("ax5YUmkWf_Y", null, true)]
    [InlineData("", "https://www.tiktok.com/@bluelock_anime/video/7445032961012927752", true)] // oficial fuera de YouTube
    [InlineData("", null, false)]
    [InlineData("", "file:///c:/video.mp4", false)]
    [InlineData("ax5YUmkWf_Y", "https://www.tiktok.com/@x/video/1", false)] // una fuente, no dos
    public void Video_AcceptsYouTubeIdOrOfficialPage(string youTube, string? page, bool valid) =>
        Assert.Equal(valid, new CatalogVideo { YouTube = youTube, Page = page }.HasValidSource);

    // ── Director ───────────────────────────────────────────────────────────

    [Fact]
    public void ParseResponse_ReadsScenesAndShots()
    {
        var parsed = ShotDirector.ParseResponse("""
            {"scenes":[
              {"n":1,"shots":[{"at":"David corre","show":"plano:s1-trailer-003"},{"at":"","show":"poster: X"}]},
              {"scene":2,"shots":[{"at":"se desmaya","show":"gap: Lucy desmayada","card":"Lucy | se desmaya"}]},
              {"shots":[]}
            ]}
            """);
        Assert.Single(parsed[1]); // "at" vacío se descarta
        Assert.Equal(new DirectorShot("se desmaya", "gap: Lucy desmayada", "Lucy | se desmaya"), parsed[2][0]);
        Assert.Equal(2, parsed.Count);
    }

    [Fact]
    public void Apply_ValidatesIdsUsabilityRepeatsAndAnchors()
    {
        var plan = Plan(
            "David corre sin mirar atrás mientras la ciudad arde detrás de él.",
            "Lucy, en cambio, sueña con la luna y con escapar.");
        var proposal = new Dictionary<int, List<DirectorShot>>
        {
            [1] =
            [
                new("David corre", "plano:s1-trailer-003"),
                new("sin mirar", "plano:no-existe-001"),          // no existe
                new("la ciudad arde", "plano:s1-trailer-009"),    // no usable
            ],
            [2] =
            [
                new("Lucy en cambio", "plano:s1-trailer-007"),
                new("y con escapar", "plano:mv-watson-002"),      // mismo momento que s1-trailer-012
                new("algo que no dice", "card: X"),               // «at» que no está en la narración
            ],
        };
        var outcome = ShotDirector.Apply(plan, proposal, Catalog());

        // El inexistente va con otro plano de David; después no queda ninguno libre que tenga que ver.
        Assert.Equal(["plano: s1-trailer-003", "plano: s1-trailer-012"], plan.Scenes[0].Shots!.Select(s => s.Show));
        Assert.Equal(["plano: s1-trailer-007"], plan.Scenes[1].Shots!.Select(s => s.Show));
        Assert.Equal(3, outcome.Planos);
        Assert.Equal(4, outcome.Issues.Count);
        Assert.Equal("Cyberpunk: Edgerunners", plan.Catalog);
    }

    [Fact]
    public void Apply_RepeatedShot_TakesTheFirstFreeAlternative()
    {
        var plan = Plan("David corre por la calle.", "La noche sigue igual.");
        ShotDirector.Apply(plan, new Dictionary<int, List<DirectorShot>>
        {
            [1] = [new("David corre", "plano:s1-trailer-003")],
            [2] = [new("La noche", "plano:s1-trailer-003", Alternatives: ["s1-trailer-003", "no-existe", "mv-watson-001", "s1-trailer-012"])],
        }, Catalog());
        Assert.Equal("plano: mv-watson-001", plan.Scenes[1].Shots![0].Show);
    }

    [Fact]
    public void Apply_AGapGoesToTheClosestFreeShot_AndOnlyWithoutOneToACard()
    {
        var plan = Plan("Lucy se desmaya en sus brazos y todo se apaga.", "Un dato que nada tiene que ver.");
        var outcome = ShotDirector.Apply(plan, new Dictionary<int, List<DirectorShot>>
        {
            [1] = [new("Lucy se desmaya", "gap: Lucy desmayada en brazos de David", "Lucy | se desmaya")],
            [2] = [new("Un dato", "gap: un gráfico", "Dato | detalle")],
        }, Catalog());

        Assert.Equal("plano: s1-trailer-007", plan.Scenes[0].Shots![0].Show); // Lucy aparece ahí
        Assert.Equal("card: Dato | detalle", plan.Scenes[1].Shots![0].Show);
        Assert.Equal("un gráfico", plan.Scenes[1].Shots![0].Gap);
        Assert.Equal(1, outcome.Gaps);
        Assert.Equal(1, outcome.Planos);
    }

    [Fact]
    public void Reserved_ShotsOnlyGoToTheirScene()
    {
        var reserved = ShotDirector.ParseReserved("""
            {"scenes":[{"n":2,"ids":["plano:s1-trailer-012","no-existe"]},{"n":9,"ids":["s1-trailer-003"]},{"n":1,"ids":["mv-watson-002"]}]}
            """, Catalog(), scenes: 2);
        Assert.Equal(["s1-trailer-012"], reserved[2]); // la 9 no existe; mv-watson-002 es el mismo momento que 012
        Assert.Single(reserved);

        var plan = Plan("David aparece por primera vez.", "David sangra.");
        ShotDirector.Apply(plan, new Dictionary<int, List<DirectorShot>> { [1] = [new("David aparece", "plano:s1-trailer-012")] }, Catalog(), reserved);
        Assert.Equal("plano: s1-trailer-003", plan.Scenes[0].Shots![0].Show); // el 012 está guardado
        Assert.Equal("plano: s1-trailer-012", plan.Scenes[1].Shots![0].Show); // sin propuesta: va el reservado
    }

    [Theory]
    [InlineData("Cyberpunk: Edgerunners Temporada 2", "Cyberpunk: Edgerunners 2")]
    [InlineData("Cyberpunk: Edgerunners (Season 2)", "Cyberpunk: Edgerunners 2")]
    [InlineData("Cyberpunk: Edgerunners T2", "Cyberpunk: Edgerunners 2")]
    [InlineData("Frieren Temporada 1", "Frieren")]
    [InlineData("Cyberpunk: Edgerunners", "Cyberpunk: Edgerunners")]
    public void SeasonTitle_MatchesHowAniListNamesSeasons(string written, string expected) =>
        Assert.Equal(expected, MentionImageService.SeasonTitle(written));

    [Fact]
    public void ShowsSomeoneElse_KnowsAliases()
    {
        var catalog = Catalog();
        catalog.Cast = [new() { Name = "David Martinez" }, new() { Name = "Weak Kingsley", Aliases = ["King"] }];
        var david = catalog.Find("s1-trailer-003")!;
        Assert.True(ShotDirector.ShowsSomeoneElse("King decide devolver el dinero.", david, catalog));
        Assert.False(ShotDirector.ShowsSomeoneElse("King recuerda a David.", david, catalog));
        Assert.False(ShotDirector.ShowsSomeoneElse("La ciudad no perdona.", david, catalog)); // no nombra a nadie
    }

    [Fact]
    public void Relevance_CountsSharedWordsAndNamedCharacters()
    {
        var rose = Shot("x", "mv", 1, "Weak le regala una rosa a Avida", ["Weak Kingsley"]);
        Assert.True(ShotDirector.Relevance("Weak le ofrece la rosa", rose) > ShotDirector.Relevance("La ciudad duerme", rose));
        Assert.Equal(0, ShotDirector.Relevance("La ciudad duerme", rose));
    }

    [Fact]
    public void Apply_CharacterAlreadyPresented_GoesToAnUnusedShotWhereTheyAppear()
    {
        var plan = Plan("David Martínez llega a Night City.", "Años después, David vuelve a caer.", "Y David no se rinde.", "David otra vez.");
        ShotDirector.Apply(plan, new Dictionary<int, List<DirectorShot>>
        {
            [1] = [new("David Martínez llega", "character: David Martinez")],
            [2] = [new("Años después", "plano:s1-trailer-003"), new("David vuelve", "character: David Martinez")],
            [3] = [new("Y David", "character: David Martinez")],
            [4] = [new("David otra vez", "character: David Martinez")],
        }, Catalog());

        Assert.Equal("character: David Martinez", plan.Scenes[0].Shots![0].Show); // primera presentación: retrato
        Assert.Equal("plano: s1-trailer-012", plan.Scenes[1].Shots![1].Show);    // 003 ya usado: el siguiente donde aparece
        // mv-watson-002 comparte momento con 012: no hay más planos nuevos de David → retrato otra vez.
        Assert.Equal("character: David Martinez", plan.Scenes[2].Shots![0].Show);
        Assert.Equal("character: David Martinez", plan.Scenes[3].Shots![0].Show);
    }

    [Fact]
    public void Apply_FirstShotWithoutAnchor_StartsWithTheScene_AndEmptyScenesGetKeyArt()
    {
        var plan = Plan("¿Quién no recuerda el final de la serie?", "Nadie lo olvida.");
        var outcome = ShotDirector.Apply(plan, new Dictionary<int, List<DirectorShot>>
        {
            [1] = [new("palabras inventadas", "plano:s1-trailer-007")],
        }, Catalog());

        Assert.Equal("Quién no recuerda", plan.Scenes[0].Shots![0].At);
        Assert.Equal("plano: s1-trailer-007", plan.Scenes[0].Shots![0].Show);
        Assert.Equal("keyart", plan.Scenes[1].Shots![0].Show);
        Assert.NotNull(plan.Scenes[1].Shots![0].Gap);
        Assert.Equal(1, outcome.Gaps);
    }

    [Fact]
    public void Apply_ShotsMustMoveForward()
    {
        var plan = Plan("Lucy mira la luna y Lucy mira la luna otra vez.");
        ShotDirector.Apply(plan, new Dictionary<int, List<DirectorShot>>
        {
            [1] = [new("Lucy mira", "plano:s1-trailer-007"), new("Lucy mira", "plano:s1-trailer-003"), new("otra vez", "poster: X")],
        }, Catalog());
        // El segundo «Lucy mira» encaja con la segunda vez que se dice, no con la primera.
        Assert.Equal(3, plan.Scenes[0].Shots!.Count);
        var starts = plan.Scenes[0].Shots!.Select(s => s.At).ToList();
        Assert.Equal(["Lucy mira", "Lucy mira", "otra vez"], starts);
    }

    [Fact]
    public void Report_ShowsDescriptionsAndGaps()
    {
        var plan = Plan("David corre sin mirar atrás.", "Ella se desmaya.");
        var catalog = Catalog();
        ShotDirector.Apply(plan, new Dictionary<int, List<DirectorShot>>
        {
            [1] = [new("David corre", "plano:s1-trailer-003")],
            [2] = [new("se desmaya", "gap: un desmayo", "Lucy | se desmaya")],
        }, catalog);
        var report = ShotDirector.Report(plan, catalog);
        Assert.Contains("«David corre» → `s1-trailer-003` (Tráiler T1, 0.0s): {David Martinez} David corre por un pasillo", report);
        Assert.Contains("- esc 2 «se desmaya»: un desmayo → `card: Lucy | se desmaya`", report);
        Assert.Contains("1 planos del catálogo (50%), 1 huecos (50%)", report);
    }

    [Fact]
    public void Plano_IsAShotKind_AndSurvivesTheIntroductionLedger()
    {
        var r = ShotReference.Parse("plano: s1-trailer-003");
        Assert.Equal(ShotKind.Plano, r.Kind);
        Assert.Equal("s1-trailer-003", r.Value);
        var plan = Plan("a b c d", "e f g h");
        plan.Scenes[0].Shots = [new() { At = "a", Show = "plano: s1-trailer-003" }];
        plan.Scenes[1].Shots = [new() { At = "e", Show = "plano: s1-trailer-007" }];
        var intro = IntroductionLedger.Apply(plan);
        Assert.Empty(intro.Changes);
    }

    // ── Elección sin repetir en el render ─────────────────────────────────

    private static FootageLibrary Library()
    {
        FootageSegment Seg(string id, double t, int moment) => new(t, 2, id + ".jpg", t + 1, moment, id);
        return new FootageLibrary(
        [
            new FootagePool("s1-trailer", "trailer", "s1.mp4",
                [Seg("s1-trailer-003", 3, 1), Seg("s1-trailer-004", 6, 2), Seg("s1-trailer-005", 9, 3), Seg("s1-trailer-020", 40, 4)]),
        ]);
    }

    /// <summary>Con las tomas revisadas, lo que sigue es el mismo plano reencuadrado o el próximo elegido: nunca otro.</summary>
    [Fact]
    public void ReviewedShots_NeverFillWithAnUnchosenPlano()
    {
        var pick = Library().PickShot("s1-trailer-004", 3)! with { Offset = 1 };
        var again = VideoRenderService.Reframed(pick);
        Assert.Equal(pick.Segment.Id, again.Segment.Id);
        Assert.True(again.Again);
        Assert.Equal(0, again.Offset);
        Assert.False(VideoRenderService.Reframed(again).Again);

        List<ShotReference?> specs = [new(ShotKind.Plano, "a"), new(ShotKind.Card, "12 años"), null, new(ShotKind.Plano, "b")];
        Assert.Equal("b", VideoRenderService.NextPlano(specs, 1));
        Assert.Null(VideoRenderService.NextPlano(specs, 3));

        // Una toma larga no se parte: dura hasta la siguiente ancla.
        var shots = ShotTiming.PlanAnchoredShots([12], [[0.0, 9.0]], pace: _ => (2.3, double.MaxValue, 0.8));
        Assert.Equal([0, 1], shots.Select(s => s.Slot));
    }

    [Fact]
    public void PickShot_ById_ClipWhenLongEnough()
    {
        var library = Library();
        var pick = library.PickShot("s1-trailer-004", 3);
        Assert.NotNull(pick);
        Assert.True(pick.AsClip); // 2 s cubren el 60% de 3 s
        Assert.False(library.PickShot("s1-trailer-005", 4)!.AsClip);
        Assert.Null(library.PickShot("no-existe", 3));
    }

    [Fact]
    public void PickFollowing_ContinuesTheSameSceneWithoutTakingReservedOrUsed()
    {
        var library = Library();
        library.Reserved.Add("s1-trailer-004"); // lo eligió el director para otra frase
        var first = library.PickShot("s1-trailer-003", 3)!;
        var next = library.PickFollowing(first, 3);
        Assert.Equal("s1-trailer-005", next!.Segment.Id);
        // Después de 005 no queda nada cerca (020 está a 31 s): no hay continuación, nunca uno cualquiera.
        Assert.Null(library.PickFollowing(next, 3));
    }

    [Fact]
    public void Revalidate_KeepsReviewedShotsEvenWhenTheyRepeat()
    {
        const string shot = "plano: s1-trailer-012";
        VideoPlan Plan(string second) => new()
        {
            ShotsReviewed = true,
            Scenes =
            [
                new() { Narration = "David aparece.", Shots = [new() { At = "David aparece", Show = shot }] },
                new() { Narration = "David vuelve.", Shots = [new() { At = "David vuelve", Show = second }] },
            ],
        };
        var plan = Plan(shot);
        Assert.Empty(ShotDirector.Revalidate(plan, Catalog()).Issues);
        Assert.All(plan.Scenes, s => Assert.Equal(shot, s.Shots![0].Show));
        Assert.Throws<InvalidOperationException>(() => ShotDirector.Revalidate(Plan("plano: no-existe"), Catalog()));
    }
}
