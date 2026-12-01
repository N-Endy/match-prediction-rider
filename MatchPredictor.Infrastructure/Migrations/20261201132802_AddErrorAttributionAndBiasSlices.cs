using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddErrorAttributionAndBiasSlices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BiasSliceReports",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    WindowDays = table.Column<int>(type: "integer", nullable: false),
                    SliceDimension = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SliceKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Market = table.Column<int>(type: "integer", nullable: true),
                    SampleCount = table.Column<int>(type: "integer", nullable: false),
                    HitRate = table.Column<double>(type: "double precision", nullable: false),
                    ExpectedProbability = table.Column<double>(type: "double precision", nullable: false),
                    CalibrationBias = table.Column<double>(type: "double precision", nullable: false),
                    BrierScore = table.Column<double>(type: "double precision", nullable: false),
                    FlatStakeRoiPercent = table.Column<double>(type: "double precision", nullable: true),
                    AverageClvPercent = table.Column<double>(type: "double precision", nullable: true),
                    IsColdPocket = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BiasSliceReports", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PredictionErrorAttributions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ForecastObservationId = table.Column<int>(type: "integer", nullable: false),
                    PredictionId = table.Column<int>(type: "integer", nullable: true),
                    FixtureKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    MatchLocalDate = table.Column<DateOnly>(type: "date", nullable: false),
                    League = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    HomeTeam = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    AwayTeam = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Market = table.Column<int>(type: "integer", nullable: false),
                    PredictedOutcome = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OutcomeOccurred = table.Column<bool>(type: "boolean", nullable: false),
                    CalibratedProbability = table.Column<double>(type: "double precision", nullable: false),
                    BookmakerProbability = table.Column<double>(type: "double precision", nullable: true),
                    CalculatorProbability = table.Column<double>(type: "double precision", nullable: true),
                    StatisticalProbability = table.Column<double>(type: "double precision", nullable: true),
                    MlProbability = table.Column<double>(type: "double precision", nullable: true),
                    PublishDecimalOdds = table.Column<double>(type: "double precision", nullable: true),
                    CloseDecimalOdds = table.Column<double>(type: "double precision", nullable: true),
                    ClvPercent = table.Column<double>(type: "double precision", nullable: true),
                    BlendedBrierLoss = table.Column<double>(type: "double precision", nullable: false),
                    BookmakerBrierLoss = table.Column<double>(type: "double precision", nullable: true),
                    CalculatorBrierLoss = table.Column<double>(type: "double precision", nullable: true),
                    StatisticalBrierLoss = table.Column<double>(type: "double precision", nullable: true),
                    MlBrierLoss = table.Column<double>(type: "double precision", nullable: true),
                    ModelVsBookmakerGap = table.Column<double>(type: "double precision", nullable: true),
                    BestSignalName = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    WorstSignalName = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PrimaryFailureTag = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RiskLevelAtPublish = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    RecommendPublishAtPublish = table.Column<bool>(type: "boolean", nullable: true),
                    LineupAdjustedAtPublish = table.Column<bool>(type: "boolean", nullable: false),
                    AttributedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PredictionErrorAttributions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BiasSliceReports_WindowDays_SliceDimension_IsColdPocket",
                table: "BiasSliceReports",
                columns: new[] { "WindowDays", "SliceDimension", "IsColdPocket" });

            migrationBuilder.CreateIndex(
                name: "IX_BiasSliceReports_WindowDays_SliceDimension_SliceKey",
                table: "BiasSliceReports",
                columns: new[] { "WindowDays", "SliceDimension", "SliceKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PredictionErrorAttributions_ForecastObservationId",
                table: "PredictionErrorAttributions",
                column: "ForecastObservationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PredictionErrorAttributions_MatchLocalDate_Market",
                table: "PredictionErrorAttributions",
                columns: new[] { "MatchLocalDate", "Market" });

            migrationBuilder.CreateIndex(
                name: "IX_PredictionErrorAttributions_MatchLocalDate_PrimaryFailureTag",
                table: "PredictionErrorAttributions",
                columns: new[] { "MatchLocalDate", "PrimaryFailureTag" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BiasSliceReports");

            migrationBuilder.DropTable(
                name: "PredictionErrorAttributions");
        }
    }
}
