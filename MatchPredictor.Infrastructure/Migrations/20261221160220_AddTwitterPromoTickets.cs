using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTwitterPromoTickets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TwitterPromoTickets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SlateDate = table.Column<DateOnly>(type: "date", nullable: false),
                    SlotKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    CombinedOdds = table.Column<decimal>(type: "numeric(10,3)", precision: 10, scale: 3, nullable: false),
                    EstimatedHitProbability = table.Column<decimal>(type: "numeric(6,4)", precision: 6, scale: 4, nullable: false),
                    LegCount = table.Column<int>(type: "integer", nullable: false),
                    BookingCode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    BookingUrl = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    BookedCount = table.Column<int>(type: "integer", nullable: false),
                    DiagnosticsReceiptJson = table.Column<string>(type: "TEXT", nullable: false),
                    PreMatchTweetText = table.Column<string>(type: "TEXT", nullable: false),
                    SkipReason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    IsPostedToTwitter = table.Column<bool>(type: "boolean", nullable: false),
                    PostedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SettledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RealizedUnitsPnl = table.Column<decimal>(type: "numeric(10,2)", precision: 10, scale: 2, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TwitterPromoTickets", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TwitterPromoTicketLegs",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TwitterPromoTicketId = table.Column<int>(type: "integer", nullable: false),
                    PredictionId = table.Column<int>(type: "integer", nullable: false),
                    FixtureKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    HomeTeam = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    AwayTeam = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    League = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    KickoffUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    KickoffLocalLabel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    MarketCategory = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    PredictedOutcome = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DecimalOdds = table.Column<decimal>(type: "numeric(10,3)", precision: 10, scale: 3, nullable: false),
                    CalibratedProbability = table.Column<decimal>(type: "numeric(6,4)", precision: 6, scale: 4, nullable: false),
                    BookmakerProbability = table.Column<decimal>(type: "numeric(6,4)", precision: 6, scale: 4, nullable: true),
                    HasStatisticalSignal = table.Column<bool>(type: "boolean", nullable: false),
                    IsHotLeagueSlice = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    SettledScore = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    SettledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TwitterPromoTicketLegs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TwitterPromoTicketLegs_TwitterPromoTickets_TwitterPromoTick~",
                        column: x => x.TwitterPromoTicketId,
                        principalTable: "TwitterPromoTickets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TwitterPromoTicketLegs_PredictionId",
                table: "TwitterPromoTicketLegs",
                column: "PredictionId");

            migrationBuilder.CreateIndex(
                name: "IX_TwitterPromoTicketLegs_Status",
                table: "TwitterPromoTicketLegs",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_TwitterPromoTicketLegs_TwitterPromoTicketId",
                table: "TwitterPromoTicketLegs",
                column: "TwitterPromoTicketId");

            migrationBuilder.CreateIndex(
                name: "IX_TwitterPromoTickets_SlateDate_SlotKind",
                table: "TwitterPromoTickets",
                columns: new[] { "SlateDate", "SlotKind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TwitterPromoTickets_Status",
                table: "TwitterPromoTickets",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TwitterPromoTicketLegs");

            migrationBuilder.DropTable(
                name: "TwitterPromoTickets");
        }
    }
}
