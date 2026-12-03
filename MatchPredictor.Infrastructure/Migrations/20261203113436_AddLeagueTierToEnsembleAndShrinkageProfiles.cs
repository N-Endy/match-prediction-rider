using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddLeagueTierToEnsembleAndShrinkageProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EnsembleWeightProfiles_Market",
                table: "EnsembleWeightProfiles");

            migrationBuilder.DropIndex(
                name: "IX_DisagreementShrinkageProfiles_Market",
                table: "DisagreementShrinkageProfiles");

            migrationBuilder.AddColumn<string>(
                name: "LeagueTier",
                table: "EnsembleWeightProfiles",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Global");

            migrationBuilder.AddColumn<string>(
                name: "LeagueTier",
                table: "DisagreementShrinkageProfiles",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Global");

            migrationBuilder.CreateIndex(
                name: "IX_EnsembleWeightProfiles_Market_LeagueTier",
                table: "EnsembleWeightProfiles",
                columns: new[] { "Market", "LeagueTier" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DisagreementShrinkageProfiles_Market_LeagueTier",
                table: "DisagreementShrinkageProfiles",
                columns: new[] { "Market", "LeagueTier" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EnsembleWeightProfiles_Market_LeagueTier",
                table: "EnsembleWeightProfiles");

            migrationBuilder.DropIndex(
                name: "IX_DisagreementShrinkageProfiles_Market_LeagueTier",
                table: "DisagreementShrinkageProfiles");

            migrationBuilder.DropColumn(
                name: "LeagueTier",
                table: "EnsembleWeightProfiles");

            migrationBuilder.DropColumn(
                name: "LeagueTier",
                table: "DisagreementShrinkageProfiles");

            migrationBuilder.CreateIndex(
                name: "IX_EnsembleWeightProfiles_Market",
                table: "EnsembleWeightProfiles",
                column: "Market",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DisagreementShrinkageProfiles_Market",
                table: "DisagreementShrinkageProfiles",
                column: "Market",
                unique: true);
        }
    }
}
