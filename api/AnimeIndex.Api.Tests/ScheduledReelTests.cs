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
    public async Task Publish_UploadsAndPublishesTheApprovedVideo()
    {
        var meta = new MetaStub("""{"data":[{"caption":"Otra cosa","timestamp":"2027-01-05T10:00:00+0000"}]}""");
        var uploads = 0;

        var id = await Service(meta).PublishAsync(Reel, Video, Now, (_, _, _) => { uploads++; return Task.FromResult("https://x/v.mp4"); });

        Assert.Equal("publicado", id);
        Assert.Equal(1, uploads);
        Assert.Equal(1, meta.Published);
        Assert.Contains("13+a%C3%B1os", meta.ContainerForm);
    }

    [Fact]
    public async Task Publish_WhenAlreadyOnTheAccount_DoesNothing_EvenWithoutTheFile()
    {
        // Meta puede devolver los saltos de línea de otra forma.
        var meta = new MetaStub("""{"data":[{"caption":"Hoy cumple 13 años.\r\n\r\n¿Te acordás? ","timestamp":"2027-01-05T15:10:00+0000","permalink":"p"}]}""");

        Assert.Null(await Service(meta).PublishAsync(Reel, null, Now, NoUpload));
        Assert.Equal(0, meta.Published);
    }

    [Fact]
    public async Task Publish_SameTextFromAnotherYear_DoesNotCount()
    {
        var meta = new MetaStub("""{"data":[{"caption":"Hoy cumple 13 años.\n\n¿Te acordás?","timestamp":"2026-01-05T15:10:00+0000"}]}""");

        Assert.Equal("publicado", await Service(meta).PublishAsync(Reel, Video, Now, (_, _, _) => Task.FromResult("https://x/v.mp4")));
    }

    [Fact]
    public async Task Publish_IfTheAccountCannotBeRead_DoesNotPublish()
    {
        var meta = new MetaStub("""{"error":{"code":2}}""", HttpStatusCode.InternalServerError);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(meta).PublishAsync(Reel, Video, Now, NoUpload));
        Assert.Equal(0, meta.Published);
    }

    [Theory]
    [InlineData(true, "no es el video aprobado")]
    [InlineData(false, "Falta el video")]
    public async Task Publish_WrongOrMissingVideo_IsRefusedBeforeUploading(bool hasFile, string reason)
    {
        var meta = new MetaStub("""{"data":[]}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Service(meta).PublishAsync(Reel, hasFile ? [9, 9] : null, Now, NoUpload));

        Assert.Contains(reason, ex.Message);
        Assert.Equal(0, meta.Published);
    }

    [Fact]
    public async Task Rehearse_CreatesTheContainer_ButNeverPublishes()
    {
        var meta = new MetaStub("""{"data":[]}""");

        await Service(meta).RehearseAsync(Video, (_, _, _) => Task.FromResult("https://x/v.mp4"));

        Assert.NotEqual("", meta.ContainerForm);
        Assert.Equal(0, meta.Published);
    }

    private static Task<string> NoUpload(byte[] _, string __, CancellationToken ___) =>
        throw new Xunit.Sdk.XunitException("No tenía que subir nada");

    private static ScheduledReelService Service(HttpMessageHandler handler) => new(new MetaGraphApiClient(
        new SingleClientFactory(new HttpClient(handler)),
        new InstagramSettings { AccessToken = "t", IgUserId = "1" },
        NullLogger<MetaGraphApiClient>.Instance));

    private sealed class MetaStub(string published, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Published { get; private set; }
        public string ContainerForm { get; private set; } = "";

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
                return Json("""{"id":"publicado"}""");
            }
            return Json("""{"status_code":"FINISHED"}""");
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body) };
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
