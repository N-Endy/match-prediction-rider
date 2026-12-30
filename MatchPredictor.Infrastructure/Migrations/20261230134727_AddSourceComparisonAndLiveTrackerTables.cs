using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSourceComparisonAndLiveTrackerTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LiveMarketGateStates",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Market = table.Column<int>(type: "integer", nullable: false),
                    IsPromoted = table.Column<bool>(type: "boolean", nullable: false),
                    PromotedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastEvaluatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SettledRecommendationCount = table.Column<int>(type: "integer", nullable: false),
                    SettledSampleCount = table.Column<int>(type: "integer", nullable: false),
                    Recent30dShare = table.Column<double>(type: "double precision", nullable: false),
                    MaxBucketCalibrationError = table.Column<double>(type: "double precision", nullable: false),
                    SampleBrierScore = table.Column<double>(type: "double precision", nullable: false),
                    BaselineBrierScore = table.Column<double>(type: "double precision", nullable: false),
                    PassedFirstHalf = table.Column<bool>(type: "boolean", nullable: false),
                    PassedSecondHalf = table.Column<bool>(type: "boolean", nullable: false),
                    StatusReason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LiveMarketGateStates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LiveMatchTracks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    FixtureKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    MatchLocalDate = table.Column<DateOnly>(type: "date", nullable: false),
                    KickoffUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    League = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    HomeTeam = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    AwayTeam = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    LiveScoreEventId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SportyBetEventId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Phase = table.Column<int>(type: "integer", nullable: false),
                    Minute = table.Column<int>(type: "integer", nullable: true),
                    StoppageMinute = table.Column<int>(type: "integer", nullable: true),
                    HomeGoals = table.Column<int>(type: "integer", nullable: false),
                    AwayGoals = table.Column<int>(type: "integer", nullable: false),
                    HtHomeGoals = table.Column<int>(type: "integer", nullable: true),
                    HtAwayGoals = table.Column<int>(type: "integer", nullable: true),
                    HomeRedCards = table.Column<int>(type: "integer", nullable: false),
                    AwayRedCards = table.Column<int>(type: "integer", nullable: false),
                    PreMatchLambdaHome = table.Column<double>(type: "double precision", nullable: true),
                    PreMatchLambdaAway = table.Column<double>(type: "double precision", nullable: true),
                    LambdaSource = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    LastFeedUpdateUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastChangeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FeedFailureCount = table.Column<int>(type: "integer", nullable: false),
                    FinalRegularTimeScore = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LiveMatchTracks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SourceComparisons",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    FixtureKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    MatchLocalDate = table.Column<DateOnly>(type: "date", nullable: false),
                    MatchDateTimeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    League = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    HomeTeam = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    AwayTeam = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    MarketGroup = table.Column<int>(type: "integer", nullable: false),
                    SourcePick = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SourceP1 = table.Column<double>(type: "double precision", nullable: true),
                    SourceP2 = table.Column<double>(type: "double precision", nullable: true),
                    SourceP3 = table.Column<double>(type: "double precision", nullable: true),
                    AppPick = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AppP1 = table.Column<double>(type: "double precision", nullable: true),
                    AppP2 = table.Column<double>(type: "double precision", nullable: true),
                    AppP3 = table.Column<double>(type: "double precision", nullable: true),
                    AppPublishedPick = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    AgreementType = table.Column<int>(type: "integer", nullable: false),
                    ConvictionDeltaPp = table.Column<double>(type: "double precision", nullable: false),
                    PredictionRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevisionCount = table.Column<int>(type: "integer", nullable: false),
                    IsFrozen = table.Column<bool>(type: "boolean", nullable: false),
                    CapturedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ActualScore = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    IsVoid = table.Column<bool>(type: "boolean", nullable: false),
                    SourceCorrect = table.Column<bool>(type: "boolean", nullable: true),
                    AppCorrect = table.Column<bool>(type: "boolean", nullable: true),
                    SourceBrier = table.Column<double>(type: "double precision", nullable: true),
                    AppBrier = table.Column<double>(type: "double precision", nullable: true),
                    SettledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceComparisons", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LiveModelSamples",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    LiveMatchTrackId = table.Column<int>(type: "integer", nullable: false),
                    Minute = table.Column<int>(type: "integer", nullable: false),
                    HomeGoals = table.Column<int>(type: "integer", nullable: false),
                    AwayGoals = table.Column<int>(type: "integer", nullable: false),
                    HomeRedCards = table.Column<int>(type: "integer", nullable: false),
                    AwayRedCards = table.Column<int>(type: "integer", nullable: false),
                    Market = table.Column<int>(type: "integer", nullable: false),
                    Line = table.Column<decimal>(type: "numeric(4,1)", precision: 4, scale: 1, nullable: true),
                    ModelProbability = table.Column<double>(type: "double precision", nullable: false),
                    NaiveBaselineProbability = table.Column<double>(type: "double precision", nullable: true),
                    BookImpliedProbability = table.Column<double>(type: "double precision", nullable: true),
                    ModelVersion = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    OutcomeOccurred = table.Column<bool>(type: "boolean", nullable: true),
                    IsVoid = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SettledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LiveModelSamples", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LiveModelSamples_LiveMatchTracks_LiveMatchTrackId",
                        column: x => x.LiveMatchTrackId,
                        principalTable: "LiveMatchTracks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "LiveRecommendations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    LiveMatchTrackId = table.Column<int>(type: "integer", nullable: false),
                    IssuedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    IssuedMinute = table.Column<int>(type: "integer", nullable: false),
                    ScoreAtIssue = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Market = table.Column<int>(type: "integer", nullable: false),
                    Line = table.Column<decimal>(type: "numeric(4,1)", precision: 4, scale: 1, nullable: true),
                    Outcome = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    ModelProbability = table.Column<double>(type: "double precision", nullable: false),
                    FairOdds = table.Column<double>(type: "double precision", nullable: false),
                    OfferedOdds = table.Column<double>(type: "double precision", nullable: true),
                    EdgePct = table.Column<double>(type: "double precision", nullable: true),
                    ValidUntilUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    IsShadow = table.Column<bool>(type: "boolean", nullable: false),
                    Rationale = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    OutcomeOccurred = table.Column<bool>(type: "boolean", nullable: true),
                    IsVoid = table.Column<bool>(type: "boolean", nullable: false),
                    SettledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ModelVersion = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LiveRecommendations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LiveRecommendations_LiveMatchTracks_LiveMatchTrackId",
                        column: x => x.LiveMatchTrackId,
                        principalTable: "LiveMatchTracks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LiveMarketGateStates_Market",
                table: "LiveMarketGateStates",
                column: "Market",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LiveMatchTracks_FixtureKey_MatchLocalDate",
                table: "LiveMatchTracks",
                columns: new[] { "FixtureKey", "MatchLocalDate" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LiveMatchTracks_Phase_KickoffUtc",
                table: "LiveMatchTracks",
                columns: new[] { "Phase", "KickoffUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_LiveModelSamples_LiveMatchTrackId",
                table: "LiveModelSamples",
                column: "LiveMatchTrackId");

            migrationBuilder.CreateIndex(
                name: "IX_LiveModelSamples_Market_SettledAtUtc",
                table: "LiveModelSamples",
                columns: new[] { "Market", "SettledAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_LiveRecommendations_IsShadow_IssuedAtUtc",
                table: "LiveRecommendations",
                columns: new[] { "IsShadow", "IssuedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_LiveRecommendations_LiveMatchTrackId_Market_Line_Outcome_Sc~",
                table: "LiveRecommendations",
                columns: new[] { "LiveMatchTrackId", "Market", "Line", "Outcome", "ScoreAtIssue" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SourceComparisons_AgreementType_SettledAtUtc",
                table: "SourceComparisons",
                columns: new[] { "AgreementType", "SettledAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SourceComparisons_FixtureKey_MatchLocalDate_MarketGroup",
                table: "SourceComparisons",
                columns: new[] { "FixtureKey", "MatchLocalDate", "MarketGroup" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SourceComparisons_MatchLocalDate",
                table: "SourceComparisons",
                column: "MatchLocalDate");

            migrationBuilder.CreateIndex(
                name: "IX_SourceComparisons_SettledAtUtc",
                table: "SourceComparisons",
                column: "SettledAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LiveMarketGateStates");

            migrationBuilder.DropTable(
                name: "LiveModelSamples");

            migrationBuilder.DropTable(
                name: "LiveRecommendations");

            migrationBuilder.DropTable(
                name: "SourceComparisons");

            migrationBuilder.DropTable(
                name: "LiveMatchTracks");
        }
    }
}
