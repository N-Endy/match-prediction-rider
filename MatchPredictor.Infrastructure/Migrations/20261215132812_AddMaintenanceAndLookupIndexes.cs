using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMaintenanceAndLookupIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Predictions_CreatedAt",
                table: "Predictions",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Predictions_IsCurrentRevision_WasPublished_MatchLocalDate",
                table: "Predictions",
                columns: new[] { "IsCurrentRevision", "WasPublished", "MatchLocalDate" });

            migrationBuilder.CreateIndex(
                name: "IX_MatchScores_MatchLocalDate_HomeTeamKey_AwayTeamKey_LeagueKey",
                table: "MatchScores",
                columns: new[] { "MatchLocalDate", "HomeTeamKey", "AwayTeamKey", "LeagueKey" });

            migrationBuilder.CreateIndex(
                name: "IX_ForecastObservations_IsSettled_CreatedAt",
                table: "ForecastObservations",
                columns: new[] { "IsSettled", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Predictions_CreatedAt",
                table: "Predictions");

            migrationBuilder.DropIndex(
                name: "IX_Predictions_IsCurrentRevision_WasPublished_MatchLocalDate",
                table: "Predictions");

            migrationBuilder.DropIndex(
                name: "IX_MatchScores_MatchLocalDate_HomeTeamKey_AwayTeamKey_LeagueKey",
                table: "MatchScores");

            migrationBuilder.DropIndex(
                name: "IX_ForecastObservations_IsSettled_CreatedAt",
                table: "ForecastObservations");
        }
    }
}
