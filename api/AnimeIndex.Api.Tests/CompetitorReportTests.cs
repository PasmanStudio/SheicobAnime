using System.Net;
using System.Text.RegularExpressions;
using AnimeIndex.Scraper.Infrastructure.Instagram;
using AnimeIndex.Scraper.Infrastructure.Telegram;

namespace AnimeIndex.Api.Tests;

public class CompetitorReportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);

    private static CompetitorReel Reel(double daysAgo, long views, long comments = 0, string caption = "Título") =>
        new(Now.AddDays(-daysAgo), views, comments, "https://www.instagram.com/reel/abc/", caption);

    private static CompetitorAccount Account(string name, long before, params CompetitorReel[] week) =>
        new(name, 1000, [.. Enumerable.Range(0, 6).Select(i => Reel(10 + i, before)), .. week]);

    private static string Build(IEnumerable<CompetitorAccount> accounts, string? own = null,
        Dictionary<string, long>? previous = null, List<(string, string)>? failed = null) =>
        CompetitorReport.Build(accounts.Select(a => CompetitorReport.Analyze(a, Now)).ToList(),
            previous ?? [], failed ?? [], own, Now);

    // ── Cálculo ─────────────────────────────────────────────

    [Fact]
    public void Analyze_ComparesTheWeekEndingYesterdayAgainstThePreviousFour()
    {
        var account = Account("a", 300,
            Reel(0.5, 9),                                   // de hoy: todavía junta views
            Reel(2, 100), Reel(3, 150), Reel(7.9, 200),
            Reel(40, 99_999));                              // anterior a la ventana

        var row = CompetitorReport.Analyze(account, Now);

        Assert.Equal(3, row.Week.Count);
        Assert.Equal(150, row.WeekMedian);
        Assert.Equal(300, row.BaseMedian);
        Assert.Equal(0.5, row.Change);
        Assert.True(row.Dropped);
    }

    [Fact]
    public void Analyze_WithFewReels_DoesNotCompare()
    {
        var row = CompetitorReport.Analyze(Account("a", 300, Reel(2, 1)), Now);

        Assert.Null(row.WeekMedian);
        Assert.Null(row.Change);
        Assert.False(row.Dropped);
        Assert.Contains("pocos reels para medir", Build([Account("a", 300, Reel(2, 1))]));
    }

    [Fact]
    public void Analyze_ZeroBaseline_DoesNotCompare()
    {
        var row = CompetitorReport.Analyze(Account("a", 0, Reel(2, 5), Reel(3, 5), Reel(4, 5)), Now);

        Assert.Null(row.Change);
        Assert.DoesNotContain("∞", Build([row.Account]));
    }

    // ── Aviso de caída simultánea ───────────────────────────

    [Fact]
    public void Build_TwoAccountsHalved_WarnsAndNamesThem()
    {
        CompetitorReel[] low = [Reel(2, 100), Reel(3, 100), Reel(4, 100)];

        var text = Build([Account("yo", 300, low), Account("rival", 400, low), Account("otra", 100, low)], own: "yo");

        Assert.Contains("2 cuentas cayeron", text);
        Assert.Contains("<b>Vos</b>, @rival.", text);
    }

    [Fact]
    public void Build_OnlyOneAccountHalved_DoesNotWarn()
    {
        CompetitorReel[] low = [Reel(2, 100), Reel(3, 100), Reel(4, 100)];

        Assert.DoesNotContain("cayeron", Build([Account("a", 300, low), Account("b", 100, low)]));
    }

    // ── Reels que se dispararon ─────────────────────────────

    [Fact]
    public void Build_ListsOnlyReelsThatTripleTheirOwnBaseline()
    {
        var text = Build([
            Account("chica", 300, Reel(2, 900, 12, "Triplicó"), Reel(3, 899, 0, "Casi")),
            Account("grande", 50_000, Reel(2, 60_000, 0, "Mucho para otra, normal para ella")),
        ]);

        Assert.Contains("<b>3,0x</b> · 900 views · 12 com. · @chica", text);
        Assert.Contains("Triplicó</a>", text);
        Assert.DoesNotContain("Casi</a>", text);
        Assert.DoesNotContain("Mucho para otra", text);
    }

    [Fact]
    public void Build_OwnReelsAreNotListedAsRivals()
    {
        Assert.Contains("Ninguno esta semana", Build([Account("yo", 100, Reel(2, 5000))], own: "yo"));
    }

    // ── Texto ───────────────────────────────────────────────

    [Fact]
    public void Build_ShowsFollowerDifference_OnlyWhenThereIsAPreviousOne()
    {
        var accounts = new[] { Account("sube", 100), Account("baja", 100), Account("nueva", 100) };

        var text = Build(accounts, previous: new() { ["sube"] = 990, ["baja"] = 1013 });

        Assert.Contains("@sube: pocos reels para medir · 0 reels · 1.000 seg. (+10)", text);
        Assert.Contains("1.000 seg. (-13)", text);
        Assert.Contains("@nueva: pocos reels para medir · 0 reels · 1.000 seg.\n", text);
    }

    [Fact]
    public void Build_EscapesCaptions_AndDoesNotSplitEmojis()
    {
        var caption = "\n  <b>Ojo</b> & más " + string.Concat(Enumerable.Repeat("👨‍👩‍👧", 80)) + "\nsegunda línea";

        var text = Build([Account("a", 100, Reel(2, 900, 0, caption))]);

        Assert.Contains("&lt;b&gt;Ojo&lt;/b&gt; &amp; más", text);
        Assert.DoesNotContain("segunda", text);
        Assert.Contains("👨‍👩‍👧…</a>", text);
    }

    [Fact]
    public void Build_WorstCase_FitsInATelegramMessage()
    {
        var caption = new string('x', 300);
        var accounts = Enumerable.Range(0, 12).Select(i =>
            Account($"cuenta_con_nombre_muy_largo_{i:00}", 100, [.. Enumerable.Range(2, 5).Select(d => Reel(d, 9_999_999, 9999, caption))]));

        var visible = Regex.Replace(Build(accounts), "<[^>]+>", "");

        Assert.InRange(visible.Length, 1, 4096);
    }

    [Fact]
    public void FollowerSnapshot_IsReplacedWeekly_NotByAMidweekRun()
    {
        var snapshot = new CompetitorReport.FollowerSnapshot(Now, []);

        Assert.False(snapshot.IsStale(Now.AddDays(3)));
        Assert.True(snapshot.IsStale(Now.AddDays(7).AddMinutes(-20)));
    }

    // ── Entrada y destino ───────────────────────────────────

    [Fact]
    public void ParseUsernames_NormalizesAndRejectsAnythingElse()
    {
        Assert.Equal(["uno.dos", "tres_4"], CompetitorWatchService.ParseUsernames("@Uno.Dos, tres_4\nuno.dos"));
        Assert.Empty(CompetitorWatchService.ParseUsernames(null));

        var ex = Assert.Throws<ArgumentException>(() => CompetitorWatchService.ParseUsernames("bien,x){id}"));
        Assert.DoesNotContain("x)", ex.Message);
    }

    [Theory]
    [InlineData("123456789", true)]
    [InlineData("@sheicobanime", false)]
    [InlineData("-1001234567890", false)]
    [InlineData("0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsPrivateChat_OnlyAcceptsAPersonalChat(string? chatId, bool expected) =>
        Assert.Equal(expected, TelegramSettings.IsPrivateChat(chatId));

    // ── Lectura de la API ───────────────────────────────────

    [Fact]
    public async Task Fetch_FollowsPages_StopsAtTheWindow_AndKeepsOnlyReels()
    {
        var handler = new QueueHandler(
            Page("CURSOR1", Item("2026-12-27T10:00:00+0000", "REELS", 500), Item("2026-12-26T10:00:00+0000", "FEED", null)),
            Page("CURSOR2", Item("2026-12-20T10:00:00+0000", "REELS", 300), Item("2026-10-01T10:00:00+0000", "REELS", 9)));

        var (account, error) = await Service(handler).FetchAsync("rival", CompetitorReport.Since(Now));

        Assert.Null(error);
        Assert.Equal(2500, account!.Followers);
        Assert.Equal([500, 300], account.Reels.Select(r => r.Views));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("media.after(CURSOR1)", Uri.UnescapeDataString(handler.Requests[1].RequestUri!.Query));
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal("token-secreto", r.Headers.Authorization!.Parameter);
            Assert.DoesNotContain("token-secreto", r.RequestUri!.ToString());
        });
    }

    [Theory]
    [InlineData("""{"error":{"code":110,"message":"Invalid user id rival"}}""", "no existe o no es una cuenta profesional")]
    [InlineData("""{"error":{"code":190,"message":"rival"}}""", "el token de Instagram venció")]
    [InlineData("""{"error":{"code":999,"message":"rival"}}""", "error 999 de Meta")]
    [InlineData("<html>rival</html>", "Meta no respondió bien")]
    [InlineData("""{"error":"rival"}""", "Meta no respondió bien")]
    [InlineData("[]", "Meta no respondió bien")]
    public async Task Fetch_OnError_ExplainsWithoutNamingTheAccount(string body, string expected)
    {
        var (account, error) = await Service(new QueueHandler((HttpStatusCode.BadRequest, body))).FetchAsync("rival", Now);

        Assert.Null(account);
        Assert.Equal(expected, error);
    }

    [Theory]
    [InlineData("""{"business_discovery":{"followers_count":1,"media":null}}""")]
    [InlineData("""{"business_discovery":{"media":{"data":[{"timestamp":"2026-12-27T10:00:00+0000","media_product_type":"REELS","view_count":5,"caption":"\ud83d"}]}}}""")]
    public async Task Fetch_OddButSuccessfulReply_FailsOnlyForThatAccount(string body)
    {
        var (account, error) = await Service(new QueueHandler((HttpStatusCode.OK, body))).FetchAsync("rival", CompetitorReport.Since(Now));

        Assert.Null(account);
        Assert.Equal("Meta no respondió bien", error);
    }

    private static CompetitorWatchService Service(HttpMessageHandler handler) =>
        new(new SingleClientFactory(new HttpClient(handler)), new InstagramSettings { AccessToken = "token-secreto", IgUserId = "1" });

    private static string Item(string at, string type, long? views) =>
        $$"""{"timestamp":"{{at}}","media_product_type":"{{type}}",{{(views is null ? "" : $"\"view_count\":{views},")}}"comments_count":1,"permalink":"p"}""";

    private static (HttpStatusCode, string) Page(string cursor, params string[] items) => (HttpStatusCode.OK,
        $$"""{"business_discovery":{"followers_count":2500,"media":{"data":[{{string.Join(",", items)}}],"paging":{"cursors":{"after":"{{cursor}}"} } } } }""");

    private sealed class QueueHandler(params (HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new(responses);
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var (status, body) = _responses.Dequeue();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
