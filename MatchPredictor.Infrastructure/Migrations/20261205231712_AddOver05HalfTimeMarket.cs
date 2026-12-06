using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOver05HalfTimeMarket : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "HalfTimeScore",
                table: "Predictions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "FairOver05Ht",
                table: "MarketOddsSnapshots",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "FairUnder05Ht",
                table: "MarketOddsSnapshots",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "Over05HtOdds",
                table: "MarketOddsSnapshots",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "Under05HtOdds",
                table: "MarketOddsSnapshots",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HalfTimeScore",
                table: "ForecastObservations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "AwayHtGoalsAgainstPerMatch",
                table: "FixtureFeatureSnapshots",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "AwayHtGoalsForPerMatch",
                table: "FixtureFeatureSnapshots",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "AwayOver05HtRate",
                table: "FixtureFeatureSnapshots",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "HomeHtGoalsAgainstPerMatch",
                table: "FixtureFeatureSnapshots",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "HomeHtGoalsForPerMatch",
                table: "FixtureFeatureSnapshots",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "HomeOver05HtRate",
                table: "FixtureFeatureSnapshots",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HalfTimeScore",
                table: "AiScoreMatchScores",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MarketPublishGateStates",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Market = table.Column<int>(type: "integer", nullable: false),
                    IsPromoted = table.Column<bool>(type: "boolean", nullable: false),
                    PromotedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastEvaluatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SettledSampleCount = table.Column<int>(type: "integer", nullable: false),
                    DistinctDaysCount = table.Column<int>(type: "integer", nullable: false),
                    SettlementCoverageRate = table.Column<double>(type: "double precision", nullable: false),
                    Trailing7DayCoverageRate = table.Column<double>(type: "double precision", nullable: false),
                    ShadowBrierScore = table.Column<double>(type: "double precision", nullable: false),
                    BaselineBrierScore = table.Column<double>(type: "double precision", nullable: false),
                    ShadowEce = table.Column<double>(type: "double precision", nullable: false),
                    ShadowThresholdHitRate = table.Column<double>(type: "double precision", nullable: false),
                    ShadowQualifyingSampleCount = table.Column<int>(type: "integer", nullable: false),
                    IsPausedForLowCoverage = table.Column<bool>(type: "boolean", nullable: false),
                    StatusReason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketPublishGateStates", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MarketPublishGateStates_Market",
                table: "MarketPublishGateStates",
                column: "Market",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MarketPublishGateStates");

            migrationBuilder.DropColumn(
                name: "HalfTimeScore",
                table: "Predictions");

            migrationBuilder.DropColumn(
                name: "FairOver05Ht",
                table: "MarketOddsSnapshots");

            migrationBuilder.DropColumn(
                name: "FairUnder05Ht",
                table: "MarketOddsSnapshots");

            migrationBuilder.DropColumn(
                name: "Over05HtOdds",
                table: "MarketOddsSnapshots");

            migrationBuilder.DropColumn(
                name: "Under05HtOdds",
                table: "MarketOddsSnapshots");

            migrationBuilder.DropColumn(
                name: "HalfTimeScore",
                table: "ForecastObservations");

            migrationBuilder.DropColumn(
                name: "AwayHtGoalsAgainstPerMatch",
                table: "FixtureFeatureSnapshots");

            migrationBuilder.DropColumn(
                name: "AwayHtGoalsForPerMatch",
                table: "FixtureFeatureSnapshots");

            migrationBuilder.DropColumn(
                name: "AwayOver05HtRate",
                table: "FixtureFeatureSnapshots");

            migrationBuilder.DropColumn(
                name: "HomeHtGoalsAgainstPerMatch",
                table: "FixtureFeatureSnapshots");

            migrationBuilder.DropColumn(
                name: "HomeHtGoalsForPerMatch",
                table: "FixtureFeatureSnapshots");

            migrationBuilder.DropColumn(
                name: "HomeOver05HtRate",
                table: "FixtureFeatureSnapshots");

            migrationBuilder.DropColumn(
                name: "HalfTimeScore",
                table: "AiScoreMatchScores");
        }
    }
}
