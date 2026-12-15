using AnimeIndex.Scraper.Infrastructure.YouTube;

namespace AnimeIndex.Api.Tests;

/// <summary>Montaje dinámico: qué transición lleva cada corte, palabras en pantalla y volumen parejo.</summary>
public class YouTubeEditTests
{
    private static List<EditShot> Shots(int count, string? mood = null) =>
        Enumerable.Range(0, count).Select(i => new EditShot { Frames = 60, Scene = i, Mood = mood }).ToList();

    private static List<string> Plain(int count) => Enumerable.Repeat("Texto cualquiera.", count).ToList();

    [Fact]
    public void ChooseCuts_MostCutsAreHard_AndTheIntroIsTheBusiest()
    {
        var shots = Shots(120); // 4 minutos, 2 s por toma
        EditTimeline.ChooseCuts(shots, Plain(120), 30);

        Assert.Equal("cut", shots[0].Cut);
        var intro = shots.Take(7).Count(s => s.Cut != "cut");
        var rest = shots.Skip(7).ToList();
        Assert.True(intro >= 3);
        Assert.InRange(rest.Count(s => s.Cut != "cut"), 10, rest.Count / 4);
        Assert.True(rest.Select(s => s.Cut).Where(c => c != "cut").Distinct().Count() >= 3); // no siempre la misma
    }

    [Fact]
    public void ChooseCuts_TopicChangeZooms_StrongMoodHits_ButNeverInARow()
    {
        var shots = Shots(40);
        var narrations = Plain(40);
        narrations[12] = "Ahora, hablemos de los protagonistas.";
        shots[16].Mood = shots[17].Mood = "acción";
        EditTimeline.ChooseCuts(shots, narrations, 30);

        Assert.Equal("zoom", shots[12].Cut);
        Assert.Equal("impact", shots[16].Cut);
        Assert.Equal("cut", shots[17].Cut);
    }

    [Theory]
    [InlineData("King y Avida | Cyberpunk 2", "KING Y AVIDA")]
    [InlineData("La historia oculta de King y Avida", "LA HISTORIA OCULTA/DE KING Y AVIDA")]
    public void HookLines_SplitInTwoEvenLines(string title, string expected) =>
        Assert.Equal(expected.Split('/'), EditTimeline.HookLines(title));

    [Fact]
    public void DisplayWords_KeepTheWritingAndEndWhereTheNextStarts()
    {
        var narration = "'Watson', de Cyberpunk: ¡es — brutal!";
        var tokens = ShotTiming.Tokens(narration);
        var words = EditTimeline.DisplayWords(narration, tokens.Select((_, i) => i * 0.5).ToList(), 10, 14);

        Assert.Equal(["'Watson',", "de", "Cyberpunk:", "¡es —", "brutal!"], words.Select(w => w.Word));
        Assert.Equal(10, words[0].Start);
        Assert.Equal(words[1].Start, words[0].End);
        Assert.Equal(14, words[^1].End);
    }

    private static PcmAudio Tone(double seconds, double amplitude, int rate = 8000) => new(rate, 1,
        Enumerable.Range(0, (int)(seconds * rate)).Select(i => (short)(amplitude * 32767 * Math.Sin(i * 2 * Math.PI * 220 / rate))).ToArray());

    [Fact]
    public void Limit_OnlyTouchesThePeaks()
    {
        var audio = Tone(3, 0.2);
        for (var i = 12000; i < 12040; i++) audio.Samples[i] = (short)(audio.Samples[i] * 4); // un golpe
        var output = AudioMix.Limit(audio, 6); // x2

        var ceiling = 32767 * Math.Pow(10, -1.5 / 20);
        Assert.All(output.Samples, s => Assert.True(Math.Abs((int)s) <= ceiling + 1));
        // Lejos del pico la ganancia es exactamente la pedida: el volumen de la voz no se mueve.
        foreach (var i in new[] { 1000, 6000, 20000, 23000 })
            Assert.InRange(output.Samples[i], audio.Samples[i] * 1.995 - 3, audio.Samples[i] * 1.995 + 3);
    }

    [Fact]
    public void MusicGain_PutsAnyTrackAtTheSameDistanceFromTheVoice()
    {
        var voice = Tone(1, 0.5);
        foreach (var level in new[] { 0.1, 0.8 })
        {
            var music = Tone(1, level);
            Assert.Equal(1, AudioMix.MusicGain(voice, music, 0.12) / (0.12 * 0.5 / level), 0.05);
        }
        // Sin ducking (ratio 1) la música suma lo mismo con voz fuerte o floja.
        var mixed = AudioMix.Mix(Tone(8, 0), Tone(8, 0.5), 0.5, ratio: 1);
        Assert.InRange(mixed.Samples.Skip(24000).Take(4000).Max(s => (int)s), 8000, 8300);
    }
}
