using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSelfAwarenessClosedLoopFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AuditedAtUtc",
                table: "Predictions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RecommendPublish",
                table: "Predictions",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RiskFlagsJson",
                table: "Predictions",
                type: "character varying(1024)",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RiskLevel",
                table: "Predictions",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RiskReason",
                table: "Predictions",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "MlWeight",
                table: "EnsembleWeightProfiles",
                type: "double precision",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.CreateTable(
                name: "FeatureDriftSnapshots",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    GeneratedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReferenceWindowDays = table.Column<int>(type: "integer", nullable: false),
                    CurrentWindowDays = table.Column<int>(type: "integer", nullable: false),
                    ReferenceSnapshotCount = table.Column<int>(type: "integer", nullable: false),
                    CurrentSnapshotCount = table.Column<int>(type: "integer", nullable: false),
                    HasSignificantDrift = table.Column<bool>(type: "boolean", nullable: false),
                    HasModerateDrift = table.Column<bool>(type: "boolean", nullable: false),
                    MaxPsi = table.Column<double>(type: "double precision", nullable: false),
                    MaxWassersteinDistance = table.Column<double>(type: "double precision", nullable: false),
                    TopDriftedFeature = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    RecommendedAction = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    FeatureResultsJson = table.Column<string>(type: "text", nullable: false),
                    TriggeredChallengerRetrain = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FeatureDriftSnapshots", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LeagueThresholdProfiles",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Market = table.Column<int>(type: "integer", nullable: false),
                    League = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    ThresholdAdjustment = table.Column<double>(type: "double precision", nullable: false),
                    SampleCount = table.Column<int>(type: "integer", nullable: false),
                    HitRate = table.Column<double>(type: "double precision", nullable: false),
                    AverageCalibratedProbability = table.Column<double>(type: "double precision", nullable: false),
                    LastUpdated = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeagueThresholdProfiles", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FeatureDriftSnapshots_GeneratedAtUtc",
                table: "FeatureDriftSnapshots",
                column: "GeneratedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_LeagueThresholdProfiles_Market_League",
                table: "LeagueThresholdProfiles",
                columns: new[] { "Market", "League" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FeatureDriftSnapshots");

            migrationBuilder.DropTable(
                name: "LeagueThresholdProfiles");

            migrationBuilder.DropColumn(
                name: "AuditedAtUtc",
                table: "Predictions");

            migrationBuilder.DropColumn(
                name: "RecommendPublish",
                table: "Predictions");

            migrationBuilder.DropColumn(
                name: "RiskFlagsJson",
                table: "Predictions");

            migrationBuilder.DropColumn(
                name: "RiskLevel",
                table: "Predictions");

            migrationBuilder.DropColumn(
                name: "RiskReason",
                table: "Predictions");

            migrationBuilder.DropColumn(
                name: "MlWeight",
                table: "EnsembleWeightProfiles");
        }
    }
}
