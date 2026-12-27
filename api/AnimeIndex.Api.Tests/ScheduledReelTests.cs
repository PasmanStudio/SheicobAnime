using System.Net;
using System.Security.Cryptography;
using AnimeIndex.Scraper.Infrastructure.Instagram;
using Microsoft.Extensions.Logging.Abstractions;

namespace AnimeIndex.Api.Tests;

public class ScheduledReelTests
{
    private static readonly byte[] Video = [1, 2, 3];
    private static readonly ScheduledReel Reel = new(new DateOnly(2027, 1, 5), "2027-01-05-prueba.mp4",
        Convert.ToHexString(SHA256.HashData(Video)), "Hoy cumple 13 años.\n\n¿Te acordás?");
    private static readonly DateTimeOffset Now = new(2027, 1, 5, 16, 0, 0, TimeSpan.Zero);

    // ── Calendario ──────────────────────────────────────────

    [Fact]
    public void RealCalendar_IsValid()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "instagram", "programados.json"))) dir = dir.Parent;

        var reels = ScheduledReelService.Load(File.ReadAllText(Path.Combine(dir!.FullName, "instagram", "programados.json")));

        Assert.NotEmpty(reels);
        Assert.All(reels, r => Assert.StartsWith(r.Fecha.ToString("yyyy-MM-dd"), r.Archivo));
    }

    [Theory]
    [InlineData("2027-01-05T14:59:00Z", false)]  // 11:59 en Argentina: temprano
    [InlineData("2027-01-05T15:00:00Z", true)]   // 12:00
    [InlineData("2027-01-06T02:59:00Z", true)]   // 23:59 del 5, aunque en UTC ya sea 6
    [InlineData("2027-01-06T15:00:00Z", false)]  // al día siguiente ya no va
    [InlineData("2027-01-04T20:00:00Z", false)]
    public void DueAt_OnlyOnItsDay_FromNoonInArgentina(string now, bool expected) =>
        Assert.Equal(expected, ScheduledReelService.DueAt([Reel], DateTimeOffset.Parse(now)) is not null);

    [Theory]
    [InlineData("../secreto.mp4", "texto", "nombre de archivo")]
    [InlineData("2027-01-05-a.mp4", "", "texto")]
    [InlineData("2027-01-05-a.mp4", "#a #b #c #d #e #f", "hashtags")]
    [InlineData("2027-01-05-a.mp4", "hola @alguien", "menciones")]
    public void Load_RejectsWhatInstagramOrTheWorkflowWouldNotAccept(string file, string text, string reason)
    {
        var json = $$"""[{"fecha":"2027-01-05","archivo":"{{file}}","sha256":"{{Reel.Sha256}}","texto":"{{text}}"}]""";

        Assert.Contains(reason, Assert.Throws<FormatException>(() => ScheduledReelService.Load(json)).Message);
    }

    [Fact]
    public void Load_RejectsTwoReelsOnTheSameDay()
    {
        var one = $$"""{"fecha":"2027-01-05","archivo":"2027-01-05-a.mp4","sha256":"{{Reel.Sha256}}","texto":"x"}""";

        Assert.Throws<FormatException>(() => ScheduledReelService.Load($"[{one},{one}]"));
    }

    // ── Publicación ─────────────────────────────────────────

    [Fact]
    public async Task Run_UploadsAndPublishesTheApprovedVideo()
    {
        var meta = new MetaStub(Post("Otra cosa"));
        string? name = null;

        var outcome = await Service(meta).RunAsync(Reel, Video, Now, false, (_, n, _) => { name = n; return Uploaded; });

        Assert.Equal("publicado → publicado", outcome);
        Assert.Equal(1, meta.Published);
        Assert.Contains("13+a%C3%B1os", meta.ContainerForm);
        Assert.DoesNotContain("prueba", name);
    }

    [Theory]
    [InlineData("Hoy cumple 13 años.\r\n\r\n¿Te acordás? ")]
    [InlineData("Hoy cumple 13 años.\n¿Te acordás?")]
    [InlineData("Hoy cumple\u00a013 an\u0303os. \n\n¿Te acorda\u0301s?")]
    public async Task Run_WhenAlreadyOnTheAccount_DoesNothing_HoweverMetaSpacesIt(string caption)
    {
        var meta = new MetaStub(Post(caption));

        Assert.Equal("ya estaba publicado", await Service(meta).RunAsync(Reel, null, Now, false, NoUpload));
        Assert.Equal(0, meta.Published);
    }

    [Fact]
    public async Task Run_SameTextFromAnotherYear_DoesNotCount()
    {
        var meta = new MetaStub(Post("Hoy cumple 13 años.\n\n¿Te acordás?", "2026-01-05T15:10:00+0000"));

        await Service(meta).RunAsync(Reel, Video, Now, false, (_, _, _) => Uploaded);

        Assert.Equal(1, meta.Published);
    }

    [Theory]
    [InlineData("""{"error":{"code":2}}""", HttpStatusCode.InternalServerError)]
    [InlineData("""{"data":[]}""", HttpStatusCode.OK)]
    [InlineData("""{}""", HttpStatusCode.OK)]
    [InlineData("""{"data":[{"caption":"x"}]}""", HttpStatusCode.OK)]
    public async Task Run_IfTheAccountCannotBeRead_DoesNotPublish(string body, HttpStatusCode status)
    {
        var meta = new MetaStub(body, status);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(meta).RunAsync(Reel, Video, Now, false, NoUpload));
        Assert.Equal(0, meta.Published);
    }

    [Theory]
    [InlineData(true, "no es el video aprobado")]
    [InlineData(false, "Falta el video")]
    public async Task Run_WrongOrMissingVideo_IsRefusedBeforeUploading_AlsoInRehearsal(bool hasFile, string reason)
    {
        foreach (var rehearsal in new[] { true, false })
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Service(new MetaStub(Post("x"))).RunAsync(Reel, hasFile ? [9, 9] : null, Now, rehearsal, NoUpload));
            Assert.Contains(reason, ex.Message);
        }
    }

    [Theory]
    [InlineData("PUBLISHED", true)]
    [InlineData("FINISHED", false)]
    public async Task Run_WhenThePublishResponseIsLost_AsksWhetherItWentOut(string status, bool counts)
    {
        var meta = new MetaStub(Post("x")) { PublishFails = true, StatusAfterPublish = status };
        var run = () => Service(meta).RunAsync(Reel, Video, Now, false, (_, _, _) => Uploaded);

        if (counts) Assert.Contains("publicado", await run());
        else await Assert.ThrowsAsync<InvalidOperationException>(run);
        Assert.Equal(1, meta.Published);
    }

    [Fact]
    public async Task Run_WhenNotEvenTheStatusAnswers_SaysItDoesNotKnow()
    {
        var meta = new MetaStub(Post("x")) { PublishFails = true, StatusAfterPublish = null };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Service(meta).RunAsync(Reel, Video, Now, false, (_, _, _) => Uploaded));

        Assert.StartsWith("No se sabe si salió", ex.Message);
        Assert.Equal(1, meta.Published);
    }

    [Theory]
    [InlineData("""{"copyright_check_status":{"status":"completed","matches_found":true}}""", "ENCONTRÓ")]
    [InlineData("""{"copyright_check_status":{"status":"completed","matches_found":false}}""", "sin coincidencias")]
    [InlineData("""{"id":"contenedor"}""", "no contestó")]
    public async Task Rehearsal_ReportsCopyright_UsesTheRealText_AndNeverPublishes(string copyright, string expected)
    {
        var meta = new MetaStub(Post("x")) { Copyright = copyright };

        var outcome = await Service(meta).RunAsync(Reel, Video, Now, true, (_, _, _) => Uploaded);

        Assert.Contains(expected, outcome);
        Assert.Contains("13+a%C3%B1os", meta.ContainerForm);
        Assert.Equal(0, meta.Published);
    }

    private static Task<string> Uploaded => Task.FromResult("https://x/v.mp4");

    private static string Post(string caption, string at = "2027-01-05T15:10:00+0000") =>
        $$"""{"data":[{"caption":{{System.Text.Json.JsonSerializer.Serialize(caption)}},"timestamp":"{{at}}","permalink":"p"}]}""";

    private static Task<string> NoUpload(byte[] _, string __, CancellationToken ___) =>
        throw new Xunit.Sdk.XunitException("No tenía que subir nada");

    private static ScheduledReelService Service(HttpMessageHandler handler) => new(new MetaGraphApiClient(
        new SingleClientFactory(new HttpClient(handler)),
        new InstagramSettings { AccessToken = "t", IgUserId = "1" },
        NullLogger<MetaGraphApiClient>.Instance) { PollInterval = TimeSpan.Zero });

    private sealed class MetaStub(string published, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Published { get; private set; }
        public string ContainerForm { get; private set; } = "";
        public bool PublishFails { get; init; }
        public string? StatusAfterPublish { get; init; } = "PUBLISHED";
        public string Copyright { get; init; } = "{}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/media")) return Json(published, status);
            if (path.EndsWith("/media"))
            {
                ContainerForm = await request.Content!.ReadAsStringAsync(ct);
                return Json("""{"id":"contenedor"}""");
            }
            if (path.EndsWith("/media_publish"))
            {
                Published++;
                return PublishFails ? Json("{}", HttpStatusCode.BadGateway) : Json("""{"id":"publicado"}""");
            }
            if (Published > 0 && StatusAfterPublish is null) return Json("caído", HttpStatusCode.InternalServerError);
            return request.RequestUri.Query.Contains("copyright")
                ? Json(Copyright)
                : Json($$"""{"status_code":"{{(Published > 0 ? StatusAfterPublish : "FINISHED")}}"}""");
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body) };
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
