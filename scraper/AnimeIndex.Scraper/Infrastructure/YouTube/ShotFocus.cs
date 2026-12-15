namespace AnimeIndex.Scraper.Infrastructure.YouTube;

/// <summary>
/// De qué habla un tramo seguido del guion y con qué material se muestra. Lo marca el
/// <see cref="ShotDirector"/> leyendo el guion entero y queda en <see cref="VideoPlan.Topics"/>:
/// se puede corregir a mano y volver a renderizar.
/// </summary>
public sealed class VideoTopic
{
    /// <summary>Primera y última escena del tramo (1..n, las dos incluidas).</summary>
    public int From { get; set; }
    public int To { get; set; }
    public string About { get; set; } = "";

    /// <summary>Fuentes del catálogo que muestran ESTO: de acá salen los planos y el relleno.</summary>
    public List<string> Sources { get; set; } = [];

    /// <summary>De quiénes se habla: si sus fuentes se acaban, otro material oficial donde aparezcan.</summary>
    public List<string> Characters { get; set; } = [];

    /// <summary>
    /// El tramo cuenta en orden lo que pasa en sus fuentes (la historia de un videoclip, una
    /// escena): planos más largos, en el orden del video, y el material se le guarda.
    /// </summary>
    public bool Story { get; set; }
}

/// <summary>
/// Qué planos puede mostrar cada escena según su tema. Sin esto el relleno buscaba en
/// todo el catálogo: en la historia de un videoclip, el 38% del tiempo en pantalla era la
/// otra temporada, porque la mitad del videoclip se había gastado antes en frases
/// generales (15-dic-2026). Determinístico: no usa IA.
/// </summary>
public sealed class ShotFocus
{
    /// <summary>Más cerca = mejor. Un plano <see cref="Off"/> no se muestra nunca en esa escena.</summary>
    public const int OnTopic = 0, SameCharacters = 1, SameWorld = 2, Off = 3;

    /// <summary>Segundos que dura un plano cuando se cuenta una historia, y cuánto espera para volver.</summary>
    public const double StoryShotSeconds = 3.0, AgainAfterSeconds = 40;

    private const double WordsPerSecond = 3.2;

    private readonly VideoPlan _plan;
    private readonly SeriesCatalog _catalog;
    private readonly VideoTopic?[] _topics;
    private readonly Dictionary<string, (int From, int To)> _story = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _spare = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="reserved">Planos que muestran un momento puntual de una escena (1..n): no se adelantan.</param>
    public ShotFocus(VideoPlan plan, SeriesCatalog catalog, IReadOnlyDictionary<int, List<string>>? reserved = null)
    {
        (_plan, _catalog) = (plan, catalog);
        _topics = new VideoTopic?[plan.Scenes.Count];
        foreach (var t in plan.Topics ?? [])
            for (var i = Math.Max(1, t.From); i <= Math.Min(t.To, plan.Scenes.Count); i++) _topics[i - 1] = t;

        foreach (var story in (plan.Topics ?? []).Where(t => t.Story))
            foreach (var source in story.Sources)
            {
                _story.TryAdd(source, (story.From, story.To));
                // Antes de la historia solo salen los planos que le sobran, repartidos por todo el
                // video: los que ya eligió el plan y los que no muestran un momento contado.
                var shots = catalog.Usable.Where(s => s.Source == source).ToList();
                var kept = (reserved ?? new Dictionary<int, List<string>>()).Where(r => r.Key >= story.From)
                    .SelectMany(r => r.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var early = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < plan.Scenes.Count; i++)
                    foreach (var id in (plan.Scenes[i].Shots ?? []).Select(s => ShotReference.Parse(s.Show)).Where(r => r.Kind == ShotKind.Plano).Select(r => r.Value))
                        (i + 1 < story.From ? early : kept).Add(id);
                // Lo que se comenta DESPUÉS de la historia también se muestra con ella: cuenta la mitad.
                double Words(VideoTopic t) => plan.Scenes.Skip(t.From - 1).Take(t.To - t.From + 1).Sum(s => ShotTiming.Tokens(s.Narration).Count);
                var words = Words(story) + plan.Topics!.Where(t => t.From > story.To && t.Sources.FirstOrDefault() == source).Sum(Words) / 2;
                var needed = (int)Math.Ceiling(words / WordsPerSecond / StoryShotSeconds / story.Sources.Count);
                var free = shots.Where(s => !kept.Contains(s.Id) && !early.Contains(s.Id)).ToList();
                var extra = Math.Clamp(shots.Count - Math.Max(needed, shots.Count(s => kept.Contains(s.Id))) - early.Count, 0, free.Count);
                _spare.UnionWith(early.Except(kept));
                for (var k = 0; k < extra; k++) _spare.Add(free[k * free.Count / extra].Id);
            }
    }

    /// <summary>El tema de una escena (0..n-1), o null.</summary>
    public VideoTopic? TopicOf(int scene) => scene >= 0 && scene < _topics.Length ? _topics[scene] : null;

    public bool IsStory(int scene) => TopicOf(scene)?.Story == true;

    /// <summary>
    /// Qué tan en tema está un plano para una escena (0..n-1): <see cref="OnTopic"/> sus fuentes;
    /// <see cref="SameCharacters"/> otro material donde aparece de quien se habla; <see cref="SameWorld"/>
    /// la misma temporada sin nadie ajeno; <see cref="Off"/> otra temporada, otra obra u otro
    /// personaje, salvo que la frase los nombre. Público para tests.
    /// </summary>
    public int Rank(int scene, CatalogShot shot)
    {
        var narration = _plan.Scenes[scene].Narration;
        if (ShotDirector.ShowsSomeoneElse(narration, shot, _catalog)) return Off;
        var topic = TopicOf(scene);
        var source = _catalog.SourceOf(shot);
        var own = topic?.Sources.Contains(shot.Source, StringComparer.OrdinalIgnoreCase) == true;
        // El material de una historia no se gasta antes de contarla.
        if (_story.TryGetValue(shot.Source, out var story) && scene + 1 < story.From && !_spare.Contains(shot.Id)) return Off;
        if (topic is null) return _story.ContainsKey(shot.Source) ? SameWorld : OnTopic;
        if (own) return OnTopic;

        var named = ShotDirector.Named(narration, _catalog);
        if (shot.Chars.Any(c => named.Any(n => VideoRenderService.SameCharacter(n, c)))) return SameCharacters;
        if (source?.Season is { } season && FootageRouter.MentionedSeason(FootageRouter.Normalize(narration)) == season && shot.Chars.Count == 0) return SameCharacters;
        // Con alguien de otra temporada en cuadro no alcanza con que también esté el que se nombra.
        var mine = shot.Chars.Count(c => topic.Characters.Any(n => VideoRenderService.SameCharacter(n, c)));
        if (shot.Chars.Count > 0) return mine > 0 ? SameCharacters : topic.Characters.Count == 0 && SameOrigin(topic, source) ? SameWorld : Off;
        return SameOrigin(topic, source) ? SameWorld : Off;
    }

    /// <summary>
    /// La historia ya se contó y ahora se la comenta ("la rosa", "la corona"): sus planos pueden
    /// volver una vez, en vez de mostrar otra cosa. Público para tests.
    /// </summary>
    public bool CanReturn(int scene, CatalogShot shot) =>
        _story.TryGetValue(shot.Source, out var story) && scene + 1 > story.To && Rank(scene, shot) == OnTopic;

    /// <summary>
    /// Si se respeta el plano que eligió el director para una escena. En una historia, solo lo de su
    /// fuente. En el resto también lo de la misma temporada, y el videojuego o el detrás de
    /// escena (no muestran a un personaje equivocado): el director leyó la frase. Público para tests.
    /// </summary>
    public bool Accepts(int scene, CatalogShot shot)
    {
        var rank = Rank(scene, shot);
        if (IsStory(scene)) return rank == OnTopic;
        return rank < Off || TopicOf(scene) is not null && shot.Chars.Count == 0 && _catalog.SourceOf(shot) is { } s && Family(s.Kind) != "anime";
    }

    /// <summary>Misma temporada que las fuentes del tema, y las dos animación o las dos no (juego, detrás de escena).</summary>
    private bool SameOrigin(VideoTopic topic, CatalogSource? source) =>
        source is not null && (topic.Sources.Count == 0 || _catalog.Sources.Any(s => topic.Sources.Contains(s.Id, StringComparer.OrdinalIgnoreCase)
            && s.Season == source.Season && Family(s.Kind) == Family(source.Kind)));

    private static string Family(string kind) => kind is "game" or "making" ? kind : "anime";

    /// <summary>
    /// Puntaje para elegir entre planos: primero el tema, después lo que muestra, y en una
    /// historia también el orden (cerca y después del último plano del mismo video).
    /// </summary>
    public double Score(int scene, CatalogShot shot, CatalogShot? previous)
    {
        var rank = Rank(scene, shot);
        if (rank >= Off) return double.NegativeInfinity;
        var score = -100.0 * rank + ShotDirector.Relevance(_plan.Scenes[scene].Narration, shot);
        if (previous?.Source != shot.Source) return score;
        var ahead = shot.Start - previous.Start;
        return score + 0.6 + (IsStory(scene) ? Math.Min(2, shot.Length) : 0) - (IsStory(scene) ? Math.Min(8, (ahead >= 0 ? ahead : -2 * ahead) / 8) : 0);
    }

    /// <summary>Planos que una tanda de escenas (0..n-1) no tiene que ver en el catálogo del director.</summary>
    public IEnumerable<string> HiddenFor(int from, int to) =>
        _catalog.Usable.Where(s => Enumerable.Range(from, to - from).All(i => Rank(i, s) >= Off)).Select(s => s.Id);
}
