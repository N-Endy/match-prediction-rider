using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatchPredictor.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RepairHistoricalNoBttsForecastOutcomes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Idempotent repair for historical settled BothTeamsScore (Market = 0) "No BTTS"
            // ForecastObservations whose OutcomeOccurred previously recorded BTTS Yes instead
            // of whether the predicted "No BTTS" outcome occurred. Recomputes deterministically
            // from ActualOutcome (preferred) or parsed ActualScore so re-execution never double-flips.
            migrationBuilder.Sql(
                """
                WITH recomputed AS (
                    SELECT
                        f."Id",
                        CASE
                            WHEN LOWER(BTRIM(COALESCE(f."ActualOutcome", ''))) = 'no btts' THEN TRUE
                            WHEN LOWER(BTRIM(COALESCE(f."ActualOutcome", ''))) = 'btts' THEN FALSE
                            WHEN f."ActualScore" ~ '^\s*[0-9]+\s*[:\-–—]\s*[0-9]+\s*$' THEN
                                NOT (
                                    (regexp_match(f."ActualScore", '^\s*([0-9]+)\s*[:\-–—]\s*([0-9]+)\s*$'))[1]::int > 0
                                    AND (regexp_match(f."ActualScore", '^\s*([0-9]+)\s*[:\-–—]\s*([0-9]+)\s*$'))[2]::int > 0
                                )
                            ELSE f."OutcomeOccurred"
                        END AS expected_outcome
                    FROM "ForecastObservations" AS f
                    WHERE f."Market" = 0
                      AND f."IsSettled" = TRUE
                      AND LOWER(BTRIM(COALESCE(f."PredictedOutcome", ''))) IN ('no btts', 'btts no', 'no')
                )
                UPDATE "ForecastObservations" AS target
                SET "OutcomeOccurred" = recomputed.expected_outcome
                FROM recomputed
                WHERE target."Id" = recomputed."Id"
                  AND target."OutcomeOccurred" IS DISTINCT FROM recomputed.expected_outcome;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Data repair is intentionally non-destructive and idempotent; rolling back does not
            // re-corrupt settled "No BTTS" ForecastObservations.
        }
    }
}
