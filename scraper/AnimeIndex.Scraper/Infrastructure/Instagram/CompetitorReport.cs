using System.Globalization;
using System.Text;
using AnimeIndex.Scraper.Infrastructure.Telegram;

namespace AnimeIndex.Scraper.Infrastructure.Instagram;

/// <summary>
/// Compara cada cuenta CONTRA SÍ MISMA: diez mil views son poco para una cuenta
/// enorme y muchísimo para una que hace 300. Por eso todo se mide como múltiplo de
/// la mediana propia y nunca se ordenan las cuentas por views totales.
///
/// La semana termina ayer: un reel de hoy todavía está juntando views y bajaría la
/// mediana. No se pierde, entra en el informe siguiente.
/// </summary>
public static class CompetitorReport
{
    public const int WeekDays = 7;
    public const int BaseDays = 28;
    public const double OutlierFactor = 3;
    public const double DropFactor = 0.5;

    // Las cuentas chicas publican 2 o 3 reels por semana. Con mínimo 3 quedaban sin
    // medir 12 de 91 semanas; con 2, solo 2, y sin sumar ningún aviso de caída falso.
    private const int MinWeekReels = 2;
    private const int MinBaseReels = 5;
    private const int MaxOutliers = 8;
    private const int MaxOutliersPerAccount = 2;

    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-AR");

    public record Row(CompetitorAccount Account, IReadOnlyList<CompetitorReel> Week, double? WeekMedian, double? BaseMedian)
    {
        /// <summary>Mediana de la semana sobre la de las 4 anteriores. Null si faltan reels para comparar.</summary>
        public double? Change => BaseMedian > 0 ? WeekMedian / BaseMedian : null;
        public bool Dropped => Change <= DropFactor;
    }

    /// <summary>
    /// Seguidores guardados de un informe a otro. Se reemplaza cada semana y no en
    /// cada corrida: una manual a mitad de semana no tiene que pisar la referencia.
    /// </summary>
    public record FollowerSnapshot(DateTimeOffset At, Dictionary<string, long> Followers)
    {
        public bool IsStale(DateTimeOffset now) => now - At >= TimeSpan.FromDays(WeekDays - 1);
    }

    /// <summary>Desde cuándo hay que traer reels para poder armar el informe de <paramref name="now"/>.</summary>
    public static DateTimeOffset Since(DateTimeOffset now) => now.AddDays(-(1 + WeekDays + BaseDays));

    public static Row Analyze(CompetitorAccount account, DateTimeOffset now)
    {
        var weekEnd = now.AddDays(-1);
        var weekStart = weekEnd.AddDays(-WeekDays);
        var week = account.Reels.Where(r => r.At >= weekStart && r.At < weekEnd).ToList();
        var before = account.Reels.Where(r => r.At >= Since(now) && r.At < weekStart).ToList();
        return new Row(account, week, Median(week, MinWeekReels), Median(before, MinBaseReels));
    }

    /// <param name="previousFollowers">Seguidores del informe anterior, por cuenta. Vacío la primera vez.</param>
    /// <param name="failed">Cuentas que no se pudieron leer, con el motivo.</param>
    public static string Build(
        IReadOnlyList<Row> rows,
        IReadOnlyDictionary<string, long> previousFollowers,
        IReadOnlyList<(string Username, string Error)> failed,
        string? ownUsername,
        DateTimeOffset now)
    {
        var sb = new StringBuilder();
        var weekEnd = now.AddDays(-1);
        sb.Append(Es, $"<b>Competidores · {weekEnd.AddDays(-WeekDays):d/M} al {weekEnd:d/M}</b>\n");

        var dropped = rows.Where(r => r.Dropped).ToList();
        if (dropped.Count >= 2)
        {
            sb.Append(Es, $"\n⚠️ <b>{dropped.Count} cuentas cayeron a la mitad o más en la misma semana:</b> ");
            sb.Append(string.Join(", ", dropped.Select(r => Name(r.Account.Username, ownUsername))));
            sb.Append(". Puede ser un cambio de Instagram y no de cada cuenta.\n");
        }

        sb.Append("\n<b>Views por reel, contra las 4 semanas anteriores</b>\n");
        foreach (var row in rows.OrderByDescending(r => r.Change ?? -1))
        {
            sb.Append(Es, $"• {Name(row.Account.Username, ownUsername)}: ");
            sb.Append(row.WeekMedian is { } median
                ? string.Format(Es, "{0:N0}{1}", median, row.Change is { } c ? $" ({c.ToString("0.0", Es)}x)" : "")
                : "pocos reels para medir");
            sb.Append(Es, $" · {row.Week.Count} {(row.Week.Count == 1 ? "reel" : "reels")}");

            var views = row.Week.Sum(r => r.Views);
            if (views > 0)
                sb.Append(Es, $" · {1000.0 * row.Week.Sum(r => r.Comments) / views:0.0} com. cada 1.000");

            sb.Append(Es, $" · {row.Account.Followers:N0} seg.");
            if (previousFollowers.TryGetValue(row.Account.Username, out var before))
                sb.Append(Es, $" ({row.Account.Followers - before:+#,0;-#,0;0})");
            sb.Append('\n');
        }

        var outliers = rows
            .Where(r => r.BaseMedian > 0 && r.Account.Username != ownUsername)
            .SelectMany(r => r.Week
                .Select(reel => (r.Account.Username, Reel: reel, Factor: reel.Views / r.BaseMedian!.Value))
                .Where(x => x.Factor >= OutlierFactor)
                .OrderByDescending(x => x.Factor)
                .Take(MaxOutliersPerAccount))
            .OrderByDescending(x => x.Factor)
            .Take(MaxOutliers)
            .ToList();

        sb.Append(Es, $"\n<b>Reels que hicieron {OutlierFactor:0} veces lo habitual o más</b>\n");
        if (outliers.Count == 0) sb.Append("Ninguno esta semana.\n");
        foreach (var (username, reel, factor) in outliers)
        {
            sb.Append(Es, $"• <b>{factor:0.0}x</b> · {reel.Views:N0} views · {reel.Comments:N0} com. · {Name(username, ownUsername)}\n");
            sb.Append(Es, $"  <a href=\"{TelegramPublisherService.HtmlEscape(reel.Permalink)}\">{TelegramPublisherService.HtmlEscape(Title(reel.Caption))}</a>\n");
        }

        if (failed.Count > 0)
        {
            sb.Append("\n<b>No se pudieron leer</b>\n");
            foreach (var (username, error) in failed)
                sb.Append(Es, $"• {Name(username, ownUsername)}: {TelegramPublisherService.HtmlEscape(error)}\n");
        }

        // view_count de otra cuenta suma Facebook desde abr-2026: medido, hasta 6 veces
        // lo que muestra el perfil. La API no permite separarlo.
        sb.Append("\n<i>Las views incluyen las de Facebook si la cuenta publica en los dos lados. Mirá el reel antes de copiar la idea.</i>");

        return sb.ToString();
    }

    private static string Name(string username, string? own) => username == own ? "<b>Vos</b>" : "@" + username;

    /// <summary>Primera línea del texto, sin cortar un emoji al medio.</summary>
    private static string Title(string caption)
    {
        const int max = 70;
        var line = caption.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "Ver reel";
        var info = new StringInfo(line);
        return info.LengthInTextElements <= max ? line : info.SubstringByTextElements(0, max).TrimEnd() + "…";
    }

    private static double? Median(IReadOnlyList<CompetitorReel> reels, int min)
    {
        if (reels.Count < min) return null;
        var v = reels.Select(r => (double)r.Views).Order().ToList();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
    }
}
