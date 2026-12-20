using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMlShadowForecastLinkAndBaselineVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ForecastObservationId",
                table: "ModelShadowEvaluations",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BaselineVersion",
                table: "MarketMlModelProfiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<double>(
                name: "ShadowChampionBrierScore",
                table: "MarketMlModelProfiles",
                type: "double precision",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ModelShadowEvaluations_ForecastObservationId_Market",
                table: "ModelShadowEvaluations",
                columns: new[] { "ForecastObservationId", "Market" });

            migrationBuilder.CreateIndex(
                name: "IX_ModelShadowEvaluations_Market_IsSettled_CapturedAtUtc",
                table: "ModelShadowEvaluations",
                columns: new[] { "Market", "IsSettled", "CapturedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ModelShadowEvaluations_ForecastObservationId_Market",
                table: "ModelShadowEvaluations");

            migrationBuilder.DropIndex(
                name: "IX_ModelShadowEvaluations_Market_IsSettled_CapturedAtUtc",
                table: "ModelShadowEvaluations");

            migrationBuilder.DropColumn(
                name: "ForecastObservationId",
                table: "ModelShadowEvaluations");

            migrationBuilder.DropColumn(
                name: "BaselineVersion",
                table: "MarketMlModelProfiles");

            migrationBuilder.DropColumn(
                name: "ShadowChampionBrierScore",
                table: "MarketMlModelProfiles");
        }
    }
}
