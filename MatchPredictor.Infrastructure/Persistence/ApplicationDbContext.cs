using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Models;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace MatchPredictor.Infrastructure.Persistence;

public class ApplicationDbContext : DbContext, IDataProtectionKeyContext
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options) { }

    public DbSet<MatchData> MatchDatas => Set<MatchData>();
    public DbSet<Prediction> Predictions => Set<Prediction>();
    public DbSet<ForecastObservation> ForecastObservations => Set<ForecastObservation>();
    public DbSet<PredictionRun> PredictionRuns => Set<PredictionRun>();
    public DbSet<RegressionPrediction> RegressionPredictions => Set<RegressionPrediction>();
    public DbSet<ScrapingLog> ScrapingLogs => Set<ScrapingLog>();
    public DbSet<MatchScore> MatchScores => Set<MatchScore>();
    public DbSet<AiScoreMatchScore> AiScoreMatchScores => Set<AiScoreMatchScore>();
    public DbSet<SofaScoreMatchScore> SofaScoreMatchScores => Set<SofaScoreMatchScore>();
    public DbSet<ModelAccuracy> ModelAccuracies => Set<ModelAccuracy>();
    public DbSet<MarketCalibrationProfile> MarketCalibrationProfiles => Set<MarketCalibrationProfile>();
    public DbSet<BetaCalibrationProfile> BetaCalibrationProfiles => Set<BetaCalibrationProfile>();
    public DbSet<ThresholdProfile> ThresholdProfiles => Set<ThresholdProfile>();
    public DbSet<MetaModelProfile> MetaModelProfiles => Set<MetaModelProfile>();
    public DbSet<EnsembleWeightProfile> EnsembleWeightProfiles => Set<EnsembleWeightProfile>();
    public DbSet<IsotonicCalibrationProfile> IsotonicCalibrationProfiles => Set<IsotonicCalibrationProfile>();
    public DbSet<HistoricalBacktestSummary> HistoricalBacktestSummaries => Set<HistoricalBacktestSummary>();
    public DbSet<PromotionHistory> PromotionHistories => Set<PromotionHistory>();
    public DbSet<SourceQualityProfile> SourceQualityProfiles => Set<SourceQualityProfile>();
    public DbSet<PredictionOddsSnapshot> PredictionOddsSnapshots => Set<PredictionOddsSnapshot>();
    public DbSet<MarketOddsSnapshot> MarketOddsSnapshots => Set<MarketOddsSnapshot>();
    public DbSet<FixtureFeatureSnapshot> FixtureFeatureSnapshots => Set<FixtureFeatureSnapshot>();
    public DbSet<TeamMatchStats> TeamMatchStats => Set<TeamMatchStats>();
    public DbSet<MarketMlModelProfile> MarketMlModelProfiles => Set<MarketMlModelProfile>();
    public DbSet<Team> Teams => Set<Team>();
    public DbSet<TeamAlias> TeamAliases => Set<TeamAlias>();
    public DbSet<VisitorSession> VisitorSessions => Set<VisitorSession>();
    public DbSet<UserActivityEvent> UserActivityEvents => Set<UserActivityEvent>();
    public DbSet<BetslipSet> BetslipSets => Set<BetslipSet>();
    public DbSet<Betslip> Betslips => Set<Betslip>();
    public DbSet<BetslipSelection> BetslipSelections => Set<BetslipSelection>();
    public DbSet<MatchLineupSnapshot> MatchLineupSnapshots => Set<MatchLineupSnapshot>();
    public DbSet<ModelShadowEvaluation> ModelShadowEvaluations => Set<ModelShadowEvaluation>();
    public DbSet<LeagueCalibrationProfile> LeagueCalibrationProfiles => Set<LeagueCalibrationProfile>();
    public DbSet<LeagueThresholdProfile> LeagueThresholdProfiles => Set<LeagueThresholdProfile>();
    public DbSet<FeatureDriftSnapshot> FeatureDriftSnapshots => Set<FeatureDriftSnapshot>();
    public DbSet<PredictionErrorAttribution> PredictionErrorAttributions => Set<PredictionErrorAttribution>();
    public DbSet<BiasSliceReport> BiasSliceReports => Set<BiasSliceReport>();
    public DbSet<ColdPocketSuppressionProfile> ColdPocketSuppressionProfiles => Set<ColdPocketSuppressionProfile>();
    public DbSet<DisagreementShrinkageProfile> DisagreementShrinkageProfiles => Set<DisagreementShrinkageProfile>();
    public DbSet<OperationsDossierRecord> OperationsDossierRecords => Set<OperationsDossierRecord>();
    public DbSet<OperationsTicketRecord> OperationsTicketRecords => Set<OperationsTicketRecord>();
    public DbSet<OperationsTicketLegRecord> OperationsTicketLegRecords => Set<OperationsTicketLegRecord>();
    public DbSet<TwitterPromoTicketRecord> TwitterPromoTickets => Set<TwitterPromoTicketRecord>();
    public DbSet<TwitterPromoTicketLegRecord> TwitterPromoTicketLegs => Set<TwitterPromoTicketLegRecord>();
    public DbSet<SportyBetCacheEntry> SportyBetCacheEntries => Set<SportyBetCacheEntry>();
    public DbSet<MarketPublishGateState> MarketPublishGateStates => Set<MarketPublishGateState>();
    public DbSet<EditorialArticle> EditorialArticles => Set<EditorialArticle>();
    public DbSet<ContactMessage> ContactMessages => Set<ContactMessage>();
    public DbSet<SourceComparison> SourceComparisons => Set<SourceComparison>();
    public DbSet<LiveMatchTrack> LiveMatchTracks => Set<LiveMatchTrack>();
    public DbSet<LiveModelSample> LiveModelSamples => Set<LiveModelSample>();
    public DbSet<LiveRecommendation> LiveRecommendations => Set<LiveRecommendation>();
    public DbSet<LiveMarketGateState> LiveMarketGateStates => Set<LiveMarketGateState>();
    // Required by IDataProtectionKeyContext
    public DbSet<DataProtectionKey> DataProtectionKeys { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Configure all DateTime properties to use UTC
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTime) || property.ClrType == typeof(DateTime?))
                {
                    property.SetValueConverter(
                        new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
                            v => v.ToUniversalTime(),
                            v => DateTime.SpecifyKind(v, DateTimeKind.Utc)));
                }
            }
        }

        // Optional: Configure DataProtectionKeys table name explicitly
        modelBuilder.Entity<DataProtectionKey>(entity =>
        {
            entity.ToTable("DataProtectionKeys");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.FriendlyName).HasColumnType("TEXT");
            entity.Property(e => e.Xml).HasColumnType("TEXT");
        });

        modelBuilder.Entity<MarketCalibrationProfile>(entity =>
        {
            entity.HasIndex(e => new { e.Market, e.BucketStart }).IsUnique();
        });

        modelBuilder.Entity<Prediction>(entity =>
        {
            entity.Property(e => e.RiskLevel).HasMaxLength(16);
            entity.Property(e => e.RiskFlagsJson).HasMaxLength(1024);
            entity.Property(e => e.RiskReason).HasMaxLength(512);
            entity.HasIndex(e => new { e.MatchLocalDate, e.IsCurrentRevision, e.PredictionCategory, e.MatchLocalTime });
            entity.HasIndex(e => new { e.MatchLocalDate, e.IsCurrentRevision, e.League });
            entity.HasIndex(e => new { e.FixtureKey, e.IsCurrentRevision });
            entity.HasIndex(e => new { e.PredictionRunId, e.PredictionCategory });
            entity.HasIndex(e => new { e.PredictionRunId, e.FixtureKey, e.PredictionCategory }).IsUnique();
            // Closing-line snapshot job (every 15 min) and value-bet performance summary.
            entity.HasIndex(e => new { e.IsCurrentRevision, e.WasPublished, e.MatchDateTime });
            // Public /results track record query and nightly retention cleanup.
            entity.HasIndex(e => new { e.IsCurrentRevision, e.WasPublished, e.MatchLocalDate });
            entity.HasIndex(e => e.CreatedAt);
            entity.HasIndex(e => new { e.SettledSourceName, e.SettledSourceEventId });
        });

        modelBuilder.Entity<MatchData>(entity =>
        {
            entity.HasIndex(e => new { e.MatchLocalDate, e.MatchLocalTime });
            entity.HasIndex(e => new { e.MatchLocalDate, e.League });
            entity.HasIndex(e => e.FixtureKey);
        });

        modelBuilder.Entity<MatchScore>(entity =>
        {
            entity.Property(e => e.HomeTeamKey).HasMaxLength(512);
            entity.Property(e => e.AwayTeamKey).HasMaxLength(512);
            entity.Property(e => e.LeagueKey).HasMaxLength(512);
            entity.Property(e => e.HalfTimeScore).HasMaxLength(16);
            entity.HasIndex(e => new { e.MatchLocalDate, e.HomeTeamKey, e.AwayTeamKey, e.LeagueKey },
                "IX_MatchScores_MatchLocalDate_HomeTeamKey_AwayTeamKey_LeagueKey");
            entity.HasIndex(e => new { e.MatchTime, e.IsLive });
            entity.HasIndex(e => new { e.HomeTeamKey, e.IsLive, e.MatchTime });
            entity.HasIndex(e => new { e.AwayTeamKey, e.IsLive, e.MatchTime });
            // Finished scores only — empty keys excluded so incomplete scrapes do not collide.
            entity.HasIndex(e => new { e.MatchLocalDate, e.HomeTeamKey, e.AwayTeamKey, e.LeagueKey },
                "IX_MatchScores_FinishedFixture_Unique")
                .IsUnique()
                .HasFilter("\"IsLive\" = false AND \"HomeTeamKey\" <> '' AND \"AwayTeamKey\" <> '' AND \"LeagueKey\" <> ''")
                .HasDatabaseName("IX_MatchScores_FinishedFixture_Unique");
        });

        modelBuilder.Entity<AiScoreMatchScore>(entity =>
        {
            entity.Property(e => e.HomeTeamKey).HasMaxLength(512);
            entity.Property(e => e.AwayTeamKey).HasMaxLength(512);
            entity.Property(e => e.LeagueKey).HasMaxLength(512);
            entity.HasIndex(e => new { e.MatchLocalDate, e.HomeTeamKey, e.AwayTeamKey, e.LeagueKey });
            entity.HasIndex(e => new { e.MatchTime, e.IsLive });
            entity.HasIndex(e => new { e.HomeTeamKey, e.IsLive, e.MatchTime });
            entity.HasIndex(e => new { e.AwayTeamKey, e.IsLive, e.MatchTime });
            entity.HasIndex(e => e.SourceEventId);
        });

        modelBuilder.Entity<SofaScoreMatchScore>(entity =>
        {
            entity.Property(e => e.HomeTeamKey).HasMaxLength(512);
            entity.Property(e => e.AwayTeamKey).HasMaxLength(512);
            entity.Property(e => e.LeagueKey).HasMaxLength(512);
            entity.HasIndex(e => new { e.MatchLocalDate, e.HomeTeamKey, e.AwayTeamKey, e.LeagueKey });
            entity.HasIndex(e => new { e.MatchTime, e.IsLive });
            entity.HasIndex(e => new { e.HomeTeamKey, e.IsLive, e.MatchTime });
            entity.HasIndex(e => new { e.AwayTeamKey, e.IsLive, e.MatchTime });
            entity.HasIndex(e => e.EventId);
        });

        modelBuilder.Entity<ForecastObservation>(entity =>
        {
            entity.HasIndex(e => new { e.MatchLocalDate, e.IsCurrentRevision, e.Market, e.MatchLocalTime });
            entity.HasIndex(e => new { e.FixtureKey, e.IsCurrentRevision, e.Market });
            entity.HasIndex(e => new { e.PredictionRunId, e.Market });
            entity.HasIndex(e => new { e.PredictionRunId, e.FixtureKey, e.Market }).IsUnique();
            // Nightly calibration/threshold/meta-model rebuilds filter settled rows by window,
            // and retention cleanup deletes by (IsSettled, CreatedAt).
            entity.HasIndex(e => new { e.IsSettled, e.SettledAt });
            entity.HasIndex(e => new { e.IsSettled, e.CreatedAt });
            entity.HasIndex(e => new { e.SettledSourceName, e.SettledSourceEventId });
        });

        modelBuilder.Entity<PredictionRun>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.TargetLocalDate, e.StartedAtUtc });
            entity.HasIndex(e => new { e.RunKind, e.StartedAtUtc });
        });

        modelBuilder.Entity<PredictionOddsSnapshot>(entity =>
        {
            entity.HasIndex(e => new { e.PredictionId, e.SourceName, e.SnapshotKind })
                .IsUnique()
                .HasFilter("\"SnapshotKind\" IN (1, 2)");
            entity.HasIndex(e => new { e.SnapshotKind, e.CapturedAtUtc });
            entity.HasIndex(e => new { e.PredictionRunId, e.SnapshotKind });
        });

        modelBuilder.Entity<MarketOddsSnapshot>(entity =>
        {
            entity.HasIndex(e => new { e.MatchLocalDate, e.FixtureKey, e.SourceName });
            entity.HasIndex(e => e.CapturedAtUtc);
        });

        modelBuilder.Entity<FixtureFeatureSnapshot>(entity =>
        {
            entity.HasIndex(e => new { e.FixtureKey, e.CapturedAtUtc });
            entity.HasIndex(e => new { e.MatchLocalDate, e.FixtureKey });
        });

        modelBuilder.Entity<MatchLineupSnapshot>(entity =>
        {
            entity.HasIndex(e => new { e.FixtureKey, e.CapturedAtUtc });
            entity.HasIndex(e => new { e.MatchLocalDate, e.IsConfirmed });
        });

        modelBuilder.Entity<TeamMatchStats>(entity =>
        {
            entity.Property(e => e.LeagueKey).HasMaxLength(512);
            entity.Property(e => e.TeamName).HasMaxLength(TeamNameNormalizer.MaxIndexedValueLength);
            entity.Property(e => e.OpponentName).HasMaxLength(TeamNameNormalizer.MaxIndexedValueLength);
            entity.Property(e => e.SourceName).HasMaxLength(64);
            entity.Property(e => e.SourceMatchId).HasMaxLength(512);
            entity.HasIndex(e => new { e.SourceName, e.SourceMatchId, e.IsHome })
                .IsUnique()
                .HasFilter("\"SourceMatchId\" IS NOT NULL");
            entity.HasIndex(e => new { e.TeamName, e.KickoffUtc });
            entity.HasIndex(e => new { e.KickoffUtc, e.AvailableFromUtc });
        });

        modelBuilder.Entity<MarketMlModelProfile>(entity =>
        {
            entity.HasIndex([nameof(MarketMlModelProfile.Market)], "IX_MarketMlModelProfiles_Market_Promoted")
                .IsUnique()
                .HasFilter("\"IsPromoted\" = true");
            entity.HasIndex([nameof(MarketMlModelProfile.Market)], "IX_MarketMlModelProfiles_Market_Shadow")
                .IsUnique()
                .HasFilter("\"IsShadow\" = true");
            entity.HasIndex(e => new { e.Market, e.IsPromoted, e.IsShadow });
        });

        modelBuilder.Entity<Team>(entity =>
        {
            entity.Property(e => e.Name).HasMaxLength(TeamNameNormalizer.MaxIndexedValueLength);
            entity.Property(e => e.NormalizedName).HasMaxLength(TeamNameNormalizer.MaxIndexedValueLength);
            entity.Property(e => e.LeagueScope).HasMaxLength(TeamNameNormalizer.MaxIndexedValueLength);
            entity.HasIndex(e => new { e.NormalizedName, e.LeagueScope }).IsUnique();
        });

        modelBuilder.Entity<TeamAlias>(entity =>
        {
            entity.Property(e => e.Alias).HasMaxLength(TeamNameNormalizer.MaxIndexedValueLength);
            entity.Property(e => e.NormalizedAlias).HasMaxLength(TeamNameNormalizer.MaxIndexedValueLength);
            entity.Property(e => e.LeagueScope).HasMaxLength(TeamNameNormalizer.MaxIndexedValueLength);
            entity.Property(e => e.SourceName).HasMaxLength(TeamNameNormalizer.MaxIndexedValueLength);
            entity.HasIndex(e => new { e.NormalizedAlias, e.LeagueScope, e.SourceName }).IsUnique();
            entity.HasIndex(e => e.TeamId);
            entity.HasOne(e => e.Team)
                .WithMany(e => e.Aliases)
                .HasForeignKey(e => e.TeamId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ThresholdProfile>(entity =>
        {
            entity.HasIndex(e => e.Market).IsUnique();
        });

        modelBuilder.Entity<MetaModelProfile>(entity =>
        {
            entity.HasIndex(e => e.Market).IsUnique();
        });

        modelBuilder.Entity<EnsembleWeightProfile>(entity =>
        {
            entity.Property(e => e.LeagueTier).HasMaxLength(32).HasDefaultValue("Global");
            entity.HasIndex(e => new { e.Market, e.LeagueTier }).IsUnique();
        });

        modelBuilder.Entity<BetaCalibrationProfile>(entity =>
        {
            entity.HasIndex(e => e.Market).IsUnique();
        });

        modelBuilder.Entity<IsotonicCalibrationProfile>(entity =>
        {
            entity.HasIndex(e => e.Market).IsUnique();
        });

        modelBuilder.Entity<HistoricalBacktestSummary>(entity =>
        {
            entity.HasIndex(e => e.RunAtUtc);
        });

        modelBuilder.Entity<PromotionHistory>(entity =>
        {
            entity.HasIndex(e => new { e.EffectiveAt, e.Market });
        });

        modelBuilder.Entity<SourceQualityProfile>(entity =>
        {
            entity.HasIndex(e => new { e.SourceName, e.LeagueKey, e.TimeBucketKey }).IsUnique();
            entity.HasIndex(e => new { e.SourceName, e.ReliabilityScore });
        });

        modelBuilder.Entity<VisitorSession>(entity =>
        {
            entity.HasIndex(e => e.VisitorId);
            entity.HasIndex(e => e.SessionId).IsUnique();
            entity.HasIndex(e => e.LastSeenAt);
        });

        modelBuilder.Entity<UserActivityEvent>(entity =>
        {
            entity.HasIndex(e => new { e.CreatedAt, e.EventType });
            entity.HasIndex(e => new { e.SessionId, e.CreatedAt });
        });

        modelBuilder.Entity<ScrapingLog>(entity =>
        {
            entity.Property(e => e.EventName)
                .HasMaxLength(64)
                .HasDefaultValue("general");
            entity.HasIndex(e => new { e.EventName, e.Timestamp });
            entity.HasIndex(e => e.Timestamp);
        });

        modelBuilder.Entity<BetslipSet>(entity =>
        {
            entity.Property(e => e.RunLabel).HasMaxLength(32);
            entity.Property(e => e.DayKind).HasMaxLength(16);
            entity.HasIndex(e => new { e.SlipLocalDate, e.IsCurrent });
            entity.HasIndex(e => e.GeneratedAtUtc);
            entity.HasMany(e => e.Slips)
                .WithOne(e => e.BetslipSet)
                .HasForeignKey(e => e.BetslipSetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Betslip>(entity =>
        {
            entity.Property(e => e.Title).HasMaxLength(120);
            entity.Property(e => e.TierLabel).HasMaxLength(64);
            entity.Property(e => e.BookingCode).HasMaxLength(64);
            entity.Property(e => e.BookingUrl).HasMaxLength(512);
            entity.Property(e => e.BookingStatus).HasMaxLength(32);
            entity.Property(e => e.StatusMessage).HasMaxLength(512);
            entity.Property(e => e.IsPrivate).HasDefaultValue(false);
            entity.HasIndex(e => e.IsPrivate);
            entity.HasIndex(e => new { e.BetslipSetId, e.SlipNumber }).IsUnique();
            entity.HasMany(e => e.Selections)
                .WithOne(e => e.Betslip)
                .HasForeignKey(e => e.BetslipId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BetslipSelection>(entity =>
        {
            entity.Property(e => e.League).HasMaxLength(120);
            entity.Property(e => e.HomeTeam).HasMaxLength(120);
            entity.Property(e => e.AwayTeam).HasMaxLength(120);
            entity.Property(e => e.Market).HasMaxLength(32);
            entity.Property(e => e.PredictedOutcome).HasMaxLength(64);
            entity.Property(e => e.AiNote).HasMaxLength(512);
            entity.HasIndex(e => e.BetslipId);
            entity.HasIndex(e => e.PredictionId);
        });

        modelBuilder.Entity<ModelShadowEvaluation>(entity =>
        {
            entity.HasIndex(e => new { e.PredictionId, e.Market });
            entity.HasIndex(e => new { e.ForecastObservationId, e.Market });
            entity.HasIndex(e => new { e.IsSettled, e.CapturedAtUtc });
            entity.HasIndex(e => new { e.Market, e.IsSettled, e.CapturedAtUtc });
        });

        modelBuilder.Entity<LeagueCalibrationProfile>(entity =>
        {
            entity.HasIndex(e => new { e.Market, e.League }).IsUnique();
        });

        modelBuilder.Entity<LeagueThresholdProfile>(entity =>
        {
            entity.Property(e => e.League).HasMaxLength(160);
            entity.HasIndex(e => new { e.Market, e.League }).IsUnique();
        });

        modelBuilder.Entity<FeatureDriftSnapshot>(entity =>
        {
            entity.Property(e => e.TopDriftedFeature).HasMaxLength(120);
            entity.Property(e => e.RecommendedAction).HasMaxLength(512);
            entity.HasIndex(e => e.GeneratedAtUtc);
        });

        modelBuilder.Entity<PredictionErrorAttribution>(entity =>
        {
            entity.Property(e => e.FixtureKey).HasMaxLength(200);
            entity.Property(e => e.League).HasMaxLength(160);
            entity.Property(e => e.HomeTeam).HasMaxLength(120);
            entity.Property(e => e.AwayTeam).HasMaxLength(120);
            entity.Property(e => e.PredictedOutcome).HasMaxLength(64);
            entity.Property(e => e.BestSignalName).HasMaxLength(32);
            entity.Property(e => e.WorstSignalName).HasMaxLength(32);
            entity.Property(e => e.PrimaryFailureTag).HasMaxLength(64);
            entity.Property(e => e.RiskLevelAtPublish).HasMaxLength(16);
            entity.HasIndex(e => e.ForecastObservationId).IsUnique();
            entity.HasIndex(e => new { e.MatchLocalDate, e.Market });
            entity.HasIndex(e => new { e.MatchLocalDate, e.PrimaryFailureTag });
        });

        modelBuilder.Entity<BiasSliceReport>(entity =>
        {
            entity.Property(e => e.SliceDimension).HasMaxLength(64);
            entity.Property(e => e.SliceKey).HasMaxLength(200);
            entity.HasIndex(e => new { e.WindowDays, e.SliceDimension, e.IsColdPocket });
            entity.HasIndex(e => new { e.WindowDays, e.SliceDimension, e.SliceKey }).IsUnique();
        });

        modelBuilder.Entity<ColdPocketSuppressionProfile>(entity =>
        {
            entity.Property(e => e.League).HasMaxLength(160);
            entity.Property(e => e.Reason).HasMaxLength(512);
            entity.HasIndex(e => new { e.Market, e.League }).IsUnique();
            entity.HasIndex(e => e.IsSuppressed);
        });

        modelBuilder.Entity<DisagreementShrinkageProfile>(entity =>
        {
            entity.Property(e => e.LeagueTier).HasMaxLength(32).HasDefaultValue("Global");
            entity.HasIndex(e => new { e.Market, e.LeagueTier }).IsUnique();
        });

        modelBuilder.Entity<OperationsDossierRecord>(entity =>
        {
            entity.Property(e => e.SlateGrade).HasMaxLength(120);
            entity.Property(e => e.EngineMode).HasMaxLength(80);
            entity.Property(e => e.ExecutiveSummary).HasMaxLength(2000);
            entity.HasIndex(e => e.SlateDate).IsUnique();
            entity.HasMany(e => e.Tickets)
                .WithOne(t => t.Dossier)
                .HasForeignKey(t => t.OperationsDossierRecordId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OperationsTicketRecord>(entity =>
        {
            entity.Property(e => e.Title).HasMaxLength(160);
            entity.Property(e => e.EngineMode).HasMaxLength(80);
            entity.Property(e => e.Status).HasMaxLength(24);
            entity.HasIndex(e => new { e.SlateDate, e.PillarKind });
            entity.HasIndex(e => e.Status);
            entity.HasMany(e => e.Legs)
                .WithOne(l => l.Ticket)
                .HasForeignKey(l => l.OperationsTicketRecordId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OperationsTicketLegRecord>(entity =>
        {
            entity.Property(e => e.FixtureKey).HasMaxLength(200);
            entity.Property(e => e.HomeTeam).HasMaxLength(120);
            entity.Property(e => e.AwayTeam).HasMaxLength(120);
            entity.Property(e => e.League).HasMaxLength(160);
            entity.Property(e => e.Market).HasMaxLength(64);
            entity.Property(e => e.PredictedOutcome).HasMaxLength(64);
            entity.Property(e => e.Status).HasMaxLength(24);
            entity.HasIndex(e => e.PredictionId);
            entity.HasIndex(e => e.Status);
        });

        modelBuilder.Entity<TwitterPromoTicketRecord>(entity =>
        {
            entity.ToTable("TwitterPromoTickets");
            entity.Property(e => e.SlotKind).HasMaxLength(32);
            entity.Property(e => e.Title).HasMaxLength(120);
            entity.Property(e => e.Status).HasMaxLength(24);
            entity.Property(e => e.CombinedOdds).HasPrecision(10, 3);
            entity.Property(e => e.EstimatedHitProbability).HasPrecision(6, 4);
            entity.Property(e => e.BookingCode).HasMaxLength(32);
            entity.Property(e => e.BookingUrl).HasMaxLength(256);
            entity.Property(e => e.DiagnosticsReceiptJson).HasColumnType("TEXT");
            entity.Property(e => e.PreMatchTweetText).HasColumnType("TEXT");
            entity.Property(e => e.SkipReason).HasMaxLength(400);
            entity.Property(e => e.RealizedUnitsPnl).HasPrecision(10, 2);
            entity.HasIndex(e => new { e.SlateDate, e.SlotKind }).IsUnique();
            entity.HasIndex(e => e.Status);
            entity.HasMany(e => e.Legs)
                .WithOne(l => l.Ticket)
                .HasForeignKey(l => l.TwitterPromoTicketId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TwitterPromoTicketLegRecord>(entity =>
        {
            entity.ToTable("TwitterPromoTicketLegs");
            entity.Property(e => e.FixtureKey).HasMaxLength(200);
            entity.Property(e => e.HomeTeam).HasMaxLength(120);
            entity.Property(e => e.AwayTeam).HasMaxLength(120);
            entity.Property(e => e.League).HasMaxLength(160);
            entity.Property(e => e.KickoffLocalLabel).HasMaxLength(16);
            entity.Property(e => e.MarketCategory).HasMaxLength(48);
            entity.Property(e => e.PredictedOutcome).HasMaxLength(64);
            entity.Property(e => e.DecimalOdds).HasPrecision(10, 3);
            entity.Property(e => e.CalibratedProbability).HasPrecision(6, 4);
            entity.Property(e => e.BookmakerProbability).HasPrecision(6, 4);
            entity.Property(e => e.Status).HasMaxLength(24);
            entity.Property(e => e.SettledScore).HasMaxLength(32);
            entity.HasIndex(e => e.PredictionId);
            entity.HasIndex(e => e.Status);
        });

        modelBuilder.Entity<SportyBetCacheEntry>(entity =>
        {
            entity.ToTable("SportyBetCacheEntries");
            entity.HasKey(e => e.CacheKey);
            entity.Property(e => e.CacheKey).HasMaxLength(128);
            entity.Property(e => e.PayloadJson).HasColumnType("TEXT");
            entity.HasIndex(e => e.ExpiresAtUtc);
        });

        modelBuilder.Entity<MarketPublishGateState>(entity =>
        {
            entity.Property(e => e.StatusReason).HasMaxLength(512);
            entity.HasIndex(e => e.Market).IsUnique();
        });

        modelBuilder.Entity<EditorialArticle>(entity =>
        {
            entity.Property(e => e.Slug).HasMaxLength(180);
            entity.Property(e => e.Title).HasMaxLength(220);
            entity.Property(e => e.Category).HasMaxLength(64);
            entity.Property(e => e.ArticleKind).HasMaxLength(48);
            entity.Property(e => e.Summary).HasMaxLength(500);
            entity.Property(e => e.AuthorName).HasMaxLength(120);
            entity.Property(e => e.AuthorRole).HasMaxLength(180);
            entity.Property(e => e.ReadingTime).HasMaxLength(32);
            entity.Property(e => e.ContentHtml).HasColumnType("TEXT");
            entity.Property(e => e.DataSnapshotJson).HasColumnType("TEXT");
            entity.HasIndex(e => e.Slug).IsUnique();
            entity.HasIndex(e => new { e.IsPublished, e.PublishedAtUtc });
        });

        modelBuilder.Entity<ContactMessage>(entity =>
        {
            entity.Property(e => e.Name).HasMaxLength(100);
            entity.Property(e => e.Email).HasMaxLength(160);
            entity.Property(e => e.Topic).HasMaxLength(64);
            entity.Property(e => e.Message).HasMaxLength(2000);
            entity.HasIndex(e => e.CreatedAtUtc);
            entity.HasIndex(e => new { e.IsReviewed, e.CreatedAtUtc });
        });

        modelBuilder.Entity<SourceComparison>(entity =>
        {
            entity.ToTable("SourceComparisons");
            entity.Property(e => e.FixtureKey).HasMaxLength(256);
            entity.Property(e => e.League).HasMaxLength(160);
            entity.Property(e => e.HomeTeam).HasMaxLength(120);
            entity.Property(e => e.AwayTeam).HasMaxLength(120);
            entity.Property(e => e.SourcePick).HasMaxLength(32);
            entity.Property(e => e.AppPick).HasMaxLength(32);
            entity.Property(e => e.AppPublishedPick).HasMaxLength(32);
            entity.Property(e => e.ActualScore).HasMaxLength(32);
            entity.HasIndex(e => new { e.FixtureKey, e.MatchLocalDate, e.MarketGroup }).IsUnique();
            entity.HasIndex(e => e.MatchLocalDate);
            entity.HasIndex(e => e.SettledAtUtc);
            entity.HasIndex(e => new { e.AgreementType, e.SettledAtUtc });
        });

        modelBuilder.Entity<LiveMatchTrack>(entity =>
        {
            entity.ToTable("LiveMatchTracks");
            entity.Property(e => e.FixtureKey).HasMaxLength(256);
            entity.Property(e => e.League).HasMaxLength(160);
            entity.Property(e => e.HomeTeam).HasMaxLength(120);
            entity.Property(e => e.AwayTeam).HasMaxLength(120);
            entity.Property(e => e.LiveScoreEventId).HasMaxLength(64);
            entity.Property(e => e.SportyBetEventId).HasMaxLength(64);
            entity.Property(e => e.LambdaSource).HasMaxLength(32);
            entity.Property(e => e.FinalRegularTimeScore).HasMaxLength(32);
            entity.HasIndex(e => new { e.FixtureKey, e.MatchLocalDate }).IsUnique();
            entity.HasIndex(e => new { e.Phase, e.KickoffUtc });
        });

        modelBuilder.Entity<LiveModelSample>(entity =>
        {
            entity.ToTable("LiveModelSamples");
            entity.Property(e => e.Line).HasPrecision(4, 1);
            entity.Property(e => e.ModelVersion).HasMaxLength(48);
            entity.HasOne(e => e.Track)
                .WithMany()
                .HasForeignKey(e => e.LiveMatchTrackId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => e.LiveMatchTrackId);
            entity.HasIndex(e => new { e.Market, e.SettledAtUtc });
        });

        modelBuilder.Entity<LiveRecommendation>(entity =>
        {
            entity.ToTable("LiveRecommendations");
            entity.Property(e => e.ScoreAtIssue).HasMaxLength(16);
            entity.Property(e => e.Line).HasPrecision(4, 1);
            entity.Property(e => e.Outcome).HasMaxLength(48);
            entity.Property(e => e.Rationale).HasMaxLength(512);
            entity.Property(e => e.ModelVersion).HasMaxLength(48);
            entity.HasOne(e => e.Track)
                .WithMany()
                .HasForeignKey(e => e.LiveMatchTrackId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => new { e.LiveMatchTrackId, e.Market, e.Line, e.Outcome, e.ScoreAtIssue }).IsUnique();
            entity.HasIndex(e => new { e.IsShadow, e.IssuedAtUtc });
        });

        modelBuilder.Entity<LiveMarketGateState>(entity =>
        {
            entity.ToTable("LiveMarketGateStates");
            entity.Property(e => e.StatusReason).HasMaxLength(512);
            entity.HasIndex(e => e.Market).IsUnique();
        });
    }
}
