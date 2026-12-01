using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSelfCorrectionAndOperationsMemory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "PreLineupBrierLoss",
                table: "PredictionErrorAttributions",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "PreLineupCalibratedProbability",
                table: "PredictionErrorAttributions",
                type: "double precision",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ColdPocketSuppressionProfiles",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Market = table.Column<int>(type: "integer", nullable: false),
                    League = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    IsSuppressed = table.Column<bool>(type: "boolean", nullable: false),
                    ThresholdBoost = table.Column<double>(type: "double precision", nullable: false),
                    BetslipPenalty = table.Column<double>(type: "double precision", nullable: false),
                    SampleCount = table.Column<int>(type: "integer", nullable: false),
                    RecentRoiPercent = table.Column<double>(type: "double precision", nullable: true),
                    RecentCalibrationBias = table.Column<double>(type: "double precision", nullable: false),
                    TriggeredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CooldownUntilUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConsecutiveHealthyRuns = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ColdPocketSuppressionProfiles", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DisagreementShrinkageProfiles",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Market = table.Column<int>(type: "integer", nullable: false),
                    ShrinkageAlpha = table.Column<double>(type: "double precision", nullable: false),
                    DivergenceThreshold = table.Column<double>(type: "double precision", nullable: false),
                    DriftBonusAlpha = table.Column<double>(type: "double precision", nullable: false),
                    TrainingSampleCount = table.Column<int>(type: "integer", nullable: false),
                    HoldoutSampleCount = table.Column<int>(type: "integer", nullable: false),
                    BaselineHoldoutBrier = table.Column<double>(type: "double precision", nullable: false),
                    CandidateHoldoutBrier = table.Column<double>(type: "double precision", nullable: false),
                    IsPromoted = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DisagreementShrinkageProfiles", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OperationsDossierRecords",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SlateDate = table.Column<DateOnly>(type: "date", nullable: false),
                    GeneratedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SlateGrade = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    EngineMode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    TotalDailyRiskBudgetPercent = table.Column<decimal>(type: "numeric", nullable: false),
                    TotalFixturesAnalyzed = table.Column<int>(type: "integer", nullable: false),
                    PublishedPicksCount = table.Column<int>(type: "integer", nullable: false),
                    ExecutiveSummary = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperationsDossierRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OperationsTicketRecords",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OperationsDossierRecordId = table.Column<int>(type: "integer", nullable: false),
                    SlateDate = table.Column<DateOnly>(type: "date", nullable: false),
                    PillarKind = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    EngineMode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    CombinedOdds = table.Column<decimal>(type: "numeric", nullable: false),
                    ModelProbability = table.Column<decimal>(type: "numeric", nullable: false),
                    ImpliedProbability = table.Column<decimal>(type: "numeric", nullable: false),
                    EdgePercent = table.Column<decimal>(type: "numeric", nullable: false),
                    RecommendedUnits = table.Column<decimal>(type: "numeric", nullable: false),
                    IsPreserved = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    RealizedUnitsPnl = table.Column<decimal>(type: "numeric", nullable: false),
                    SettledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperationsTicketRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OperationsTicketRecords_OperationsDossierRecords_Operations~",
                        column: x => x.OperationsDossierRecordId,
                        principalTable: "OperationsDossierRecords",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OperationsTicketLegRecords",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OperationsTicketRecordId = table.Column<int>(type: "integer", nullable: false),
                    PredictionId = table.Column<int>(type: "integer", nullable: false),
                    FixtureKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    HomeTeam = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    AwayTeam = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    League = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Market = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PredictedOutcome = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Odds = table.Column<decimal>(type: "numeric", nullable: false),
                    ModelProbability = table.Column<decimal>(type: "numeric", nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    SettledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperationsTicketLegRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OperationsTicketLegRecords_OperationsTicketRecords_Operatio~",
                        column: x => x.OperationsTicketRecordId,
                        principalTable: "OperationsTicketRecords",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ColdPocketSuppressionProfiles_IsSuppressed",
                table: "ColdPocketSuppressionProfiles",
                column: "IsSuppressed");

            migrationBuilder.CreateIndex(
                name: "IX_ColdPocketSuppressionProfiles_Market_League",
                table: "ColdPocketSuppressionProfiles",
                columns: new[] { "Market", "League" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DisagreementShrinkageProfiles_Market",
                table: "DisagreementShrinkageProfiles",
                column: "Market",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OperationsDossierRecords_SlateDate",
                table: "OperationsDossierRecords",
                column: "SlateDate",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OperationsTicketLegRecords_OperationsTicketRecordId",
                table: "OperationsTicketLegRecords",
                column: "OperationsTicketRecordId");

            migrationBuilder.CreateIndex(
                name: "IX_OperationsTicketLegRecords_PredictionId",
                table: "OperationsTicketLegRecords",
                column: "PredictionId");

            migrationBuilder.CreateIndex(
                name: "IX_OperationsTicketLegRecords_Status",
                table: "OperationsTicketLegRecords",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_OperationsTicketRecords_OperationsDossierRecordId",
                table: "OperationsTicketRecords",
                column: "OperationsDossierRecordId");

            migrationBuilder.CreateIndex(
                name: "IX_OperationsTicketRecords_SlateDate_PillarKind",
                table: "OperationsTicketRecords",
                columns: new[] { "SlateDate", "PillarKind" });

            migrationBuilder.CreateIndex(
                name: "IX_OperationsTicketRecords_Status",
                table: "OperationsTicketRecords",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ColdPocketSuppressionProfiles");

            migrationBuilder.DropTable(
                name: "DisagreementShrinkageProfiles");

            migrationBuilder.DropTable(
                name: "OperationsTicketLegRecords");

            migrationBuilder.DropTable(
                name: "OperationsTicketRecords");

            migrationBuilder.DropTable(
                name: "OperationsDossierRecords");

            migrationBuilder.DropColumn(
                name: "PreLineupBrierLoss",
                table: "PredictionErrorAttributions");

            migrationBuilder.DropColumn(
                name: "PreLineupCalibratedProbability",
                table: "PredictionErrorAttributions");
        }
    }
}
