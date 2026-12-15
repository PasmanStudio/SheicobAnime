using AnimeIndex.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AnimeIndex.Api.Migrations
{
    /// <summary>
    /// Guarda qué video usó cada reel de noticias, para no repetir el mismo
    /// tráiler con dos notas distintas: entre oct y dic-2026 pasó 14 veces, con
    /// mediana de 932 views la primera y 265 la segunda.
    ///
    /// Lleva [DbContext] + [Migration] a propósito: el modelo usa la columna, y
    /// sin ese par EF no la aplicaría (ver AddNewsReelInsights).
    /// </summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261215000001_AddNewsReelSourceVideo")]
    public partial class AddNewsReelSourceVideo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE anime_news_items ADD COLUMN IF NOT EXISTS ig_reel_source_video text;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE anime_news_items DROP COLUMN IF EXISTS ig_reel_source_video;");
        }
    }
}
