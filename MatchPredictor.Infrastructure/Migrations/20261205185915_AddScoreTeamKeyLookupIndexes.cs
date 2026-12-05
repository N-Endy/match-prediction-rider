using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddScoreTeamKeyLookupIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_SofaScoreMatchScores_AwayTeamKey_IsLive_MatchTime",
                table: "SofaScoreMatchScores",
                columns: new[] { "AwayTeamKey", "IsLive", "MatchTime" });

            migrationBuilder.CreateIndex(
                name: "IX_SofaScoreMatchScores_HomeTeamKey_IsLive_MatchTime",
                table: "SofaScoreMatchScores",
                columns: new[] { "HomeTeamKey", "IsLive", "MatchTime" });

            migrationBuilder.CreateIndex(
                name: "IX_MatchScores_AwayTeamKey_IsLive_MatchTime",
                table: "MatchScores",
                columns: new[] { "AwayTeamKey", "IsLive", "MatchTime" });

            migrationBuilder.CreateIndex(
                name: "IX_MatchScores_HomeTeamKey_IsLive_MatchTime",
                table: "MatchScores",
                columns: new[] { "HomeTeamKey", "IsLive", "MatchTime" });

            migrationBuilder.CreateIndex(
                name: "IX_AiScoreMatchScores_AwayTeamKey_IsLive_MatchTime",
                table: "AiScoreMatchScores",
                columns: new[] { "AwayTeamKey", "IsLive", "MatchTime" });

            migrationBuilder.CreateIndex(
                name: "IX_AiScoreMatchScores_HomeTeamKey_IsLive_MatchTime",
                table: "AiScoreMatchScores",
                columns: new[] { "HomeTeamKey", "IsLive", "MatchTime" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SofaScoreMatchScores_AwayTeamKey_IsLive_MatchTime",
                table: "SofaScoreMatchScores");

            migrationBuilder.DropIndex(
                name: "IX_SofaScoreMatchScores_HomeTeamKey_IsLive_MatchTime",
                table: "SofaScoreMatchScores");

            migrationBuilder.DropIndex(
                name: "IX_MatchScores_AwayTeamKey_IsLive_MatchTime",
                table: "MatchScores");

            migrationBuilder.DropIndex(
                name: "IX_MatchScores_HomeTeamKey_IsLive_MatchTime",
                table: "MatchScores");

            migrationBuilder.DropIndex(
                name: "IX_AiScoreMatchScores_AwayTeamKey_IsLive_MatchTime",
                table: "AiScoreMatchScores");

            migrationBuilder.DropIndex(
                name: "IX_AiScoreMatchScores_HomeTeamKey_IsLive_MatchTime",
                table: "AiScoreMatchScores");
        }
    }
}
