using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Models;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class BetslipKindsSmartAccaTests
{
    [Fact]
    public void IsSmartAccaSlip_MatchesSlipNumberAndTierLabel_AndExcludesFromLadder()
    {
        var byNumber = new Betslip { SlipNumber = BetslipKinds.SmartAccaSlipNumber, TierLabel = "Custom" };
        var byTier = new Betslip { SlipNumber = 99, TierLabel = "Smart Acca (8-20x)" };
        var banker = new Betslip { SlipNumber = BetslipKinds.BankerSlipNumber, TierLabel = "Banker (2.5-6x)" };
        var ladder = new Betslip { SlipNumber = 1, TierLabel = "Daily Acca (30-100x)" };

        Assert.True(BetslipKinds.IsSmartAccaSlip(byNumber));
        Assert.True(BetslipKinds.IsSmartAccaSlip(byTier));
        Assert.False(BetslipKinds.IsSmartAccaSlip(banker));
        Assert.False(BetslipKinds.IsSmartAccaSlip(ladder));

        Assert.False(BetslipKinds.IsLadderSlip(byNumber));
        Assert.False(BetslipKinds.IsLadderSlip(byTier));
        Assert.True(BetslipKinds.IsLadderSlip(ladder));
    }

    [Theory]
    [InlineData("smartacca", BetslipRecordSection.SmartAcca)]
    [InlineData("smart-acca", BetslipRecordSection.SmartAcca)]
    [InlineData("smart", BetslipRecordSection.SmartAcca)]
    [InlineData("SMARTACCA", BetslipRecordSection.SmartAcca)]
    public void ParseSectionOrDefault_RecognizesSmartAccaAliases(string slug, BetslipRecordSection expected)
    {
        Assert.Equal(expected, BetslipKinds.ParseSectionOrDefault(slug));
        Assert.Equal("smartacca", BetslipKinds.ToSlug(BetslipRecordSection.SmartAcca));
        Assert.Equal("Smart Acca", BetslipKinds.ToDisplayName(BetslipRecordSection.SmartAcca));
    }

    [Fact]
    public void BetslipSettings_DefaultsEnableSmartAccaAndDisableCuratedSgm()
    {
        var settings = new BetslipSettings();

        Assert.True(settings.EnableSmartAccaSlip);
        Assert.False(settings.EnableCuratedSgmSlip);
        Assert.Equal(8.0, settings.SmartAccaMinOdds);
        Assert.Equal(20.0, settings.SmartAccaMaxOdds);
    }
}
