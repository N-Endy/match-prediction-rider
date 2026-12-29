using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DiagnosticsCalibrationAndBacktestTelemetry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "PromotionPValue",
                table: "IsotonicCalibrationProfiles",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MovedClvSampleCount",
                table: "HistoricalBacktestSummaries",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "PricedBetCount",
                table: "HistoricalBacktestSummaries",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "RealClvSampleCount",
                table: "HistoricalBacktestSummaries",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<double>(
                name: "PromotionPValue",
                table: "BetaCalibrationProfiles",
                type: "double precision",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PromotionPValue",
                table: "IsotonicCalibrationProfiles");

            migrationBuilder.DropColumn(
                name: "MovedClvSampleCount",
                table: "HistoricalBacktestSummaries");

            migrationBuilder.DropColumn(
                name: "PricedBetCount",
                table: "HistoricalBacktestSummaries");

            migrationBuilder.DropColumn(
                name: "RealClvSampleCount",
                table: "HistoricalBacktestSummaries");

            migrationBuilder.DropColumn(
                name: "PromotionPValue",
                table: "BetaCalibrationProfiles");
        }
    }
}
