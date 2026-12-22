using MatchPredictor.Infrastructure.Services;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class LiveScoreFeedParserTests
{
    [Fact]
    public void ParseDateFeedJson_ExtractsFtHtRegularTimeLiveAndPostponedMatches()
    {
        const string json = """
        {
          "Stages": [
            {
              "Cnm": "England",
              "Snm": "Premier League 2",
              "Events": [
                {
                  "Eid": "1800001",
                  "Eps": "FT",
                  "Esd": 20261221190000,
                  "Tr1": "1",
                  "Tr2": "2",
                  "Trh1": "0",
                  "Trh2": "1",
                  "Tr1OR": "1",
                  "Tr2OR": "2",
                  "T1": [{ "ID": "10", "Nm": "Birmingham City U21" }],
                  "T2": [{ "ID": "20", "Nm": "Reading U21" }]
                },
                {
                  "Eid": "1800002",
                  "Eps": "Postp.",
                  "Esd": 20261221190000,
                  "T1": [{ "ID": "30", "Nm": "Newcastle United U21" }],
                  "T2": [{ "ID": "40", "Nm": "AFC Bournemouth Academy" }]
                },
                {
                  "Eid": "1800003",
                  "Eps": "NS",
                  "Esd": 20261221200000,
                  "T1": [{ "ID": "50", "Nm": "Not Started A" }],
                  "T2": [{ "ID": "60", "Nm": "Not Started B" }]
                }
              ]
            },
            {
              "Cnm": "Cup",
              "Snm": "National Cup",
              "Events": [
                {
                  "Eid": "1800004",
                  "Eps": "AET",
                  "Esd": 20261221180000,
                  "Tr1": "3",
                  "Tr2": "2",
                  "Trh1": "1",
                  "Trh2": "1",
                  "Tr1OR": "2",
                  "Tr2OR": "2",
                  "T1": [{ "ID": "70", "Nm": "Home Cup" }],
                  "T2": [{ "ID": "80", "Nm": "Away Cup" }]
                },
                {
                  "Eid": "1800005",
                  "Eps": "38'",
                  "Esd": 20261221200000,
                  "Tr1": "1",
                  "Tr2": "0",
                  "T1": [{ "ID": "90", "Nm": "Live Home" }],
                  "T2": [{ "ID": "91", "Nm": "Live Away" }]
                },
                {
                  "Eid": "1800006",
                  "Eps": "Susp.",
                  "Esd": 20261221193000,
                  "T1": [{ "ID": "92", "Nm": "Susp Home" }],
                  "T2": [{ "ID": "93", "Nm": "Susp Away" }]
                }
              ]
            }
          ]
        }
        """;

        var rows = LiveScoreFeedParser.ParseDateFeedJson(json);

        Assert.Equal(5, rows.Count);

        var ft = rows.Single(r => r.SourceEventId == "livescore:1800001");
        Assert.Equal("England - Premier League 2", ft.League);
        Assert.Equal("Birmingham City U21", ft.HomeTeam);
        Assert.Equal("Reading U21", ft.AwayTeam);
        Assert.Equal("1:2", ft.Score);
        Assert.Equal("1:2", ft.RegularTimeScore);
        Assert.Equal("0:1", ft.HalfTimeScore);
        Assert.True(ft.BTTSLabel);
        Assert.False(ft.IsLive);
        Assert.Equal(new DateTime(2026, 12, 21, 19, 0, 0, DateTimeKind.Utc), ft.MatchTime);

        var postp = rows.Single(r => r.SourceEventId == "livescore:1800002");
        Assert.Equal("Postp.", postp.Score);
        Assert.False(postp.IsLive);
        Assert.False(postp.BTTSLabel);
        Assert.Null(postp.HalfTimeScore);

        var aet = rows.Single(r => r.SourceEventId == "livescore:1800004");
        Assert.Equal("3:2", aet.Score);
        Assert.Equal("2:2", aet.RegularTimeScore);
        Assert.Equal("1:1", aet.HalfTimeScore);
        Assert.False(aet.IsLive);

        var live = rows.Single(r => r.SourceEventId == "livescore:1800005");
        Assert.Equal("1:0", live.Score);
        Assert.True(live.IsLive);

        var susp = rows.Single(r => r.SourceEventId == "livescore:1800006");
        Assert.Equal("Susp.", susp.Score);
        Assert.False(susp.IsLive);
    }
}
