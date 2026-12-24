using AnimeIndex.Api.Data.Entities;
using AnimeIndex.Scraper.Infrastructure;
using AnimeIndex.Scraper.Infrastructure.AiRewrite;
using AnimeIndex.Scraper.Infrastructure.Instagram;

namespace AnimeIndex.Api.Tests;

public class OfficialChannelsTests
{
    // Títulos reales de los canales, dic-2026.
    [Theory]
    [InlineData("『劇場版ハイキュー!! VS 小さな巨人』ティザーPV｜2027年6月4日(金)公開！")]
    [InlineData("『チェンソーマン 刺客篇』ティザーPV③／Chainsaw Man –  Assassins Arc Official Trailer 3")]
    [InlineData("TV Anime \"JUJUTSU KAISEN\" Season 4 \"The Culling Game Part 2\" Trailer #1 | Premieres October 2027!")]
    [InlineData("New My Hero Academia movie | Announcement Video")]
    [InlineData("TVアニメ『SAKAMOTO DAYS』第2期 メインPV第2弾｜Season 2 Main Trailer 2｜2027.01.18 ON AIR")]
    [InlineData("TVアニメ『TANK CHAIR-戦車椅子-』Season 2 制作決定PV")]
    [InlineData("【TVアニメ化記念】『カグラバチ』スペシャルボイス付PV")]
    [InlineData("アニメ「THE CROW -楚烏-」Teaser PV｜2027年春 放送決定")]
    [InlineData("『marshmallow justice』阿良々木火憐（喜多村英梨）｜『偽物語』ノンクレジットOP映像")]
    [InlineData("ILLIT「Swingin' Magic」アニメMV｜TVアニメ『魔法の姉妹ルルットリリィ』第2クールOP主題歌")]
    public void IsAnnouncement_AcceptsRealAnnouncements(string title) =>
        Assert.True(OfficialChannels.IsAnnouncement(title));

    [Theory]
    [InlineData("TVアニメ「らんま1/2」第3期 第36話「抱きしめてTONIGHT」予告 ／ \"Ranma1/2\" Season3 #36 Preview")]
    [InlineData("【予告映像】第12話｜TVアニメ『生徒会にも穴はある！』12月26日24時30分より放送")]
    [InlineData("TV Animation\"#I'm looking for Zombie\" Ep.12 Trailer")]
    [InlineData("オリジナルTVアニメ『バーテックスフォース』WEB予告｜最終話「究極の力」")]
    [InlineData("アニメ「THE CROW -楚烏-」Official Interview｜内山昂輝 (ジャン・ジャー役)")]
    [InlineData("「ジャンプフェスタ2027」MAPPAブース オフィシャルPV ／ JUMP FESTA'27 MAPPA BOOTH OFFICIAL PV")]
    [InlineData("TVアニメ「らんま1/2」Blu-ray Disc＆DVD BOX Vol.3 発売決定CM｜2027年10月6日(水)発売")]
    [InlineData("【公式】『ルリドラゴン』6巻PV「母と娘の登山旅行！？」【週刊少年ジャンプ】")]
    [InlineData("【特報】『BLEACH』公式スピンオフ『DON’T BLEACH MY FIST』コミカライズ解禁PV【2027年春】")]
    [InlineData("ゲーム『楽園追放 -The Stellar Angel-』ティザーPV｜2026年8月21日公開")]
    [InlineData("Though I Am an Inept Villainess | 2nd Cour Final Trailer [ENG SUB] | Premieres January 10, 2027")]
    [InlineData("【EDテーマ：ピラフ星人 コメント動画】TVアニメ「マッシュル-MASHLE- 三魔対争神覚者最終試験編」2027年1月9日放送開始")]
    [InlineData("【第8回】探偵と助手の #たんもしRADIO Season2【探偵はもう、死んでいる。】")]
    public void IsAnnouncement_RejectsRealFiller(string title) =>
        Assert.False(OfficialChannels.IsAnnouncement(title));

    [Fact]
    public void ParseLine_ReadsUpload()
    {
        var u = OfficialChannels.ParseLine("S3iBRgoDH9g|~|1797735720|~|74|~|『ハイキュー!!』ティザーPV", "|~|");

        Assert.NotNull(u);
        Assert.Equal("https://www.youtube.com/watch?v=S3iBRgoDH9g", u.Url);
        Assert.Equal(74, u.DurationSeconds);
        Assert.Equal(DateTimeKind.Utc, u.PublishedAt.Kind);
        Assert.Equal(new DateTime(2026, 12, 20, 3, 2, 0, DateTimeKind.Utc), u.PublishedAt);
        Assert.EndsWith("/maxresdefault.jpg", OfficialUpload.LargeThumbnail(u.ThumbnailUrl));
    }

    [Theory]
    [InlineData("mXQ63u--ucI|~|NA|~|NA|~|Special Trailer")]       // estreno sin emitir
    [InlineData("S3iBRgoDH9g|~|1797735720|~|1800|~|Special PV")]  // demasiado largo
    [InlineData("S3iBRgoDH9g|~|1797735720|~|6|~|Teaser PV")]      // demasiado corto
    [InlineData("\" --exec x|~|1797735720|~|60|~|Teaser PV")]     // id inválido: va a la línea de comandos
    [InlineData("basura")]
    public void ParseLine_RejectsUnusable(string line) =>
        Assert.Null(OfficialChannels.ParseLine(line, "|~|"));

    [Fact]
    public void ReadDescription_DecodesJsonField()
    {
        Assert.Equal("2027年公開\nhttps://x.com",
            TrailerDownloadService.ReadDescription("id|~|74|~|t|~|\"2027年公開\\nhttps://x.com\""));
        Assert.Null(TrailerDownloadService.ReadDescription("id|~|74|~|t|~|\"\""));
        Assert.Null(TrailerDownloadService.ReadDescription("id|~|74|~|t|~|NA"));
    }

    private static NewsContent Content(string headline = "Haikyu!! vuelve al cine", bool fromAi = true, string tag = "haikyuu") =>
        new(headline, null, ["Llega en junio de 2027"], "Texto del caption.", [tag], fromAi);

    [Fact]
    public void IsPublishableTranslation_NeedsAiAndNoJapanese()
    {
        Assert.True(AnimeNewsPublisherService.IsPublishableTranslation(Content()));
        Assert.False(AnimeNewsPublisherService.IsPublishableTranslation(Content(fromAi: false)));
        Assert.False(AnimeNewsPublisherService.IsPublishableTranslation(Content("ハイキュー!! vuelve")));
        Assert.False(AnimeNewsPublisherService.IsPublishableTranslation(Content(tag: "劇場版")));
    }

    // 17:00 UTC = 14:00 en Argentina
    private static readonly DateTime Now = new(2026, 12, 23, 17, 0, 0, DateTimeKind.Utc);

    private static string? Block(string format, params (double HoursAgo, bool Official)[] reels) =>
        AnimeNewsPublisherService.ReelRunBlock(
            new AnimeNewsSettings { RunFormat = format },
            [.. reels.Select(r => (Now.AddHours(-r.HoursAgo), r.Official))], Now);

    [Fact]
    public void ReelRunBlock_CapsTheArgentineDay()
    {
        Assert.Null(Block("reel", (2, false), (4, true), (6, true)));
        Assert.NotNull(Block("reel", (1, false), (2, false), (4, true), (6, true)));
        // 15 h atrás = 23 h de ayer: no cuenta para hoy
        Assert.Null(Block("reel", (15, false), (2, false), (4, true), (6, true)));
    }

    [Fact]
    public void ReelRunBlock_ManualRunsHaveNoCap() =>
        Assert.Null(AnimeNewsPublisherService.ReelRunBlock(
            new AnimeNewsSettings { RunFormat = "reel", MaxReelsPerDay = 0 },
            [.. Enumerable.Repeat((Now.AddHours(-1), false), 6)], Now));

    [Fact]
    public void ReelRunBlock_ExpressKeepsRoomAndDistance()
    {
        Assert.Null(Block("express"));
        Assert.Null(Block("express", (2, true)));
        Assert.NotNull(Block("express", (2, true), (4, true))); // reserva los horarios fijos
        Assert.NotNull(Block("express", (1, false)));           // muy pegado al anterior
        Assert.Null(Block("reel", (1, false)));                 // una fija no espera
    }

    [Fact]
    public void ParseIndexList_ReadsRepeated()
    {
        const string response = "{\"index\": null, \"repetidas\": [1, 9, \"2\"]}";
        Assert.Equal([1], AnimeNewsPublisherService.ParseIndexList(response, "repetidas", 4));
        Assert.Empty(AnimeNewsPublisherService.ParseIndexList(response, "fuera_de_tema", 4));
    }

    // Los reels publicados del 18 al 22-dic-2026.
    private static readonly string[] Published =
    [
        "La tercera temporada del anime Dandadan revela su fecha de estreno",
        "La cuarta temporada del anime SPY x FAMILY revela su fecha de estreno",
        "Pui Pui Molcar etsrena tráiler e imagen previos a su especial",
        "El live action de The Long Summer of August 31 suma a ocho actores",
        "El anime Chainsaw Man: Shikaku-hen tiene un nuevo vídeo e imagen",
        "ONE PIECE FILM GOD VALLEY anuncia su estreno en Japón para el verano",
        "Sakamoto Days estrena tráiler de su temporada 2 con fragmento de su opening",
        "JUJUTSU KAISEN estrenará su temporada 4 en octubre de 2027",
        "Seven Sleeping Beauties anuncia su estreno en abril de 2027 con un tráiler",
        "Everyday HOST CLUB anuncia la fecha de estreno de su segunda temporada",
        "Los diarios de la boticaria temporada 3 parte 2 se estrenará en abril",
        "El anime Kindergarten Wars se estrenará el 10 de abril de 2027",
    ];

    // Lo que la IA descartó el 23-dic-2026 sin que se hubiera publicado nunca.
    [Theory]
    [InlineData("La película de Medalist revela tráiler completo, imagen principal y el tema de apertura de Tatsuya Kitani")]
    [InlineData("La película de Medalist estrena un tráiler y anuncia su canción principal, interpretada por Tatsuya Kitani")]
    [InlineData("Medalist revela tráiler completo y tema de Tatsuya Kitani")]
    [InlineData("Ikki Tousen Archetype Advent anuncia su estreno en 2027 con un tráiler e imagen")]
    [InlineData("A Returner’s Magic Should Be Special | Season 3 Production Announcement")]
    [InlineData("My Bias is Obsessed with Me estrenará anime en abril de 2027")]
    [InlineData("Otherworldly Munchkin suma dos voces y reajusta su equipo")]
    public void NamesSameWork_FalseForWorksNeverPublished(string title) =>
        Assert.DoesNotContain(Published, p => AnimeNewsPublisherService.NamesSameWork(title, p));

    [Theory]
    [InlineData("Spy×Family confirma temporada 4 para octubre de 2027", "La cuarta temporada del anime SPY x FAMILY revela su fecha", true)]
    [InlineData("La serie de anime Sekiro: No Defeat se estrenará el 6 de enero de 2027", "El anime de Sekiro: No Defeat revela su video principal", true)]
    [InlineData("TVアニメ「SEKIRO: NO DEFEAT」メインPV｜2027.1.6 ON AIR", "El anime de Sekiro: No Defeat revela su video principal", true)]
    [InlineData("『一式さんは恋を知りたい。』メインPV", "TVアニメ『一式さんは恋を知りたい。』本PV", true)]
    [InlineData("TVアニメ「帰還者の魔法は特別です」メインPV", "TVアニメ『一式さんは恋を知りたい。』メインPV", false)]
    [InlineData("ARCANADEA estrena tráiler principal", "Arcanadea estrena su video principal con Sou y SILENT SIREN", false)]
    [InlineData("ARCANADEA estrena tráiler principal", "Arcanadea estrena su video principal", true)]
    [InlineData("Oshi no Ko estrena tráiler", "El webtoon Oshi no Ichizu Sugiru Shuuchaku wo tendrá anime", false)]
    [InlineData("Medalist revela tema de Tatsuya Kitani", "Bleach estrena opening de Tatsuya Kitani", false)]
    [InlineData("Reincarnated as a Sword confirma su temporada 3", "The World's Finest Assassin Gets Reincarnated in Another World", false)]
    [InlineData("tendrá una segunda parte", "estrena tráiler", false)]
    public void NamesSameWork_ComparesTheWork(string a, string b, bool expected) =>
        Assert.Equal(expected, AnimeNewsPublisherService.NamesSameWork(a, b));

    [Fact]
    public async Task ConfirmRepeats_AsksOnlyAboutTheDoubtfulOnes()
    {
        string[] titles =
        [
            "Sakamoto Days confirma su segunda temporada", "Medalist revela tráiler completo",
            "Ikki Tousen anuncia su estreno", "My Bias is Obsessed with Me estrenará anime",
        ];
        var items = titles.Select(t => new AnimeNewsItem { Title = t }).ToList();
        string[] published = ["Sakamoto Days estrena tráiler", "Oshi no Ichizu Sugiru tendrá anime"];
        var flagged = new HashSet<int> { 0, 1, 3 };

        var asked = "";
        var confirmed = await AnimeNewsPublisherService.ConfirmRepeatsAsync(items, flagged, published, (_, question) =>
        {
            asked = question;
            return Task.FromResult(
                "{\"noticias\": [{\"n\": 0, \"publicada\": null}, {\"n\": 1, \"publicada\": 1}, {\"n\": 8, \"publicada\": 0}]}");
        });
        Assert.Equal([0, 3], confirmed.Order());
        Assert.Contains("\n0: Medalist", asked);
        Assert.Contains("\n1: My Bias", asked);
        Assert.Contains("\nP1: Oshi no Ichizu", asked);
        Assert.DoesNotContain("Sakamoto Days confirma", asked);
        Assert.DoesNotContain("Ikki", asked);

        // Si la segunda consulta falla, valen solo las confirmadas por el nombre
        confirmed = await AnimeNewsPublisherService.ConfirmRepeatsAsync(
            items, flagged, published, (_, _) => throw new HttpRequestException("503"));
        Assert.Equal([0], confirmed);

        // Sin nada publicado no hay repetidas ni consulta
        Assert.Empty(await AnimeNewsPublisherService.ConfirmRepeatsAsync(
            items, flagged, [], (_, _) => throw new InvalidOperationException()));
    }

    [Fact]
    public async Task ConfirmRepeats_RechecksTheOnesDiscardedBefore()
    {
        string[] titles =
        [
            "Sakamoto Days confirma su segunda temporada", "Medalist revela tráiler completo",
            "My Bias is Obsessed with Me estrenará anime", "Ikki Tousen anuncia su estreno",
        ];
        var items = titles.Select(t => new AnimeNewsItem { Title = t }).ToList();
        foreach (var item in items.Take(3)) item.ErrorMessage = AnimeNewsPublisherService.RepeatedReason;
        string[] published = ["Sakamoto Days estrena tráiler", "Oshi no Ichizu Sugiru tendrá anime"];
        Assert.Equal([0, 1, 2], AnimeNewsPublisherService.DiscardedAsRepeated(items).Order());

        // Se comprueban aunque la IA no las marque: Medalist, que nunca salió, vuelve
        var confirmed = await AnimeNewsPublisherService.ConfirmRepeatsAsync(
            items, new HashSet<int>(), published, (_, _) => Task.FromResult("{\"noticias\": [{\"n\": 0, \"publicada\": null}, {\"n\": 1, \"publicada\": 1}]}"));
        Assert.Equal([0, 2], confirmed.Order());

        // Con un timeout las descartadas siguen descartadas y la nueva sigue en carrera
        confirmed = await AnimeNewsPublisherService.ConfirmRepeatsAsync(
            items, new HashSet<int> { 3 }, published, (_, _) => throw new TaskCanceledException("timeout"));
        Assert.Equal([0, 1, 2], confirmed.Order());

        // Y también si la respuesta no habla de ellas: solo las libera un null explícito
        foreach (var answer in new[] { "{}", "{\"noticias\": []}", "{\"noticias\": [{\"n\": 0}, {\"n\": 1, \"publicada\": 99}]}" })
        {
            confirmed = await AnimeNewsPublisherService.ConfirmRepeatsAsync(
                items, new HashSet<int> { 3 }, published, (_, _) => Task.FromResult(answer));
            Assert.Equal([0, 1, 2], confirmed.Order());
        }
    }

    [Fact]
    public void ParseSameWork_ToleratesSloppyAnswers()
    {
        var answers = AnimeNewsPublisherService.ParseSameWork(
            "Acá va:\n```json\n{\"noticias\": [{\"n\": 0, \"publicada\": \"P1\"}, {\"n\": \"1\", \"publicada\": null}, " +
            "{\"n\": 2, \"publicada\": 7}, {\"n\": 3}, {\"n\": 9, \"publicada\": 0}, 3]}\n```", newsCount: 5, publishedCount: 2);
        Assert.Equal(new Dictionary<int, bool> { [0] = true, [1] = false }, answers);
    }

    [Fact]
    public void TrimPool_OldAnnouncementsSurviveNewerNotes()
    {
        var t0 = new DateTime(2026, 12, 24, 15, 0, 0, DateTimeKind.Utc);
        AnimeNewsItem Item(string source, string title, int hoursOld) =>
            new() { SourceKey = source, Title = title, PublishedAt = t0.AddHours(-hoursOld) };

        var medalist = Item("crunchyroll", "Medalist revela tráiler completo y tema de Tatsuya Kitani", 26);
        var official = Item("yt-toho", "TVアニメ「帰還者の魔法は特別です」第三期制作決定", 22);
        var game = Item("anmosugoi", "Nintendo Download: Big Hops Together, único de Switch 2", 1);
        var notes = Enumerable.Range(2, 5).Select(h => Item("anmosugoi", $"Encuesta de la semana {h}", h)).ToList();

        var pool = AnimeNewsPublisherService.TrimPool([game, .. notes, official, medalist], max: 4);

        Assert.Equal([notes[0], notes[1], official, medalist], pool);
        // Sin recorte solo salen las ajenas seguras
        Assert.Equal(7, AnimeNewsPublisherService.TrimPool([game, .. notes, official, medalist]).Count);
    }

    [Fact]
    public void SelectionPrompt_OnlyExpressMayChooseNothing()
    {
        Assert.Contains("corrida EXTRA", AnimeNewsPublisherService.SelectionPrompt("", "", express: true));
        Assert.DoesNotContain("corrida EXTRA", AnimeNewsPublisherService.SelectionPrompt("", "", express: false));
        Assert.Empty(AnimeNewsPublisherService.PublishedTitlesPrompt([]));
    }
}
