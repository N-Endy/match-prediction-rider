using System.Net;
using System.Text;
using System.Text.Json;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class SportyBetBookingServiceTests
{
    [Fact]
    public async Task BookGamesAsync_FetchesPastOldBookingCeiling_WhenSelectionAppearsOnPageFive()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(18, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(),
                [2] = BuildUpcomingResponse(),
                [3] = BuildUpcomingResponse(),
                [4] = BuildUpcomingResponse(),
                [5] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-5", "Rivers United", "Plateau United", "Nigeria - Premier League", kickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("SHARE5"));
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Rivers United",
                AwayTeam = "Plateau United",
                League = "Nigeria - Premier League",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(result.Success);
        Assert.Equal(1, result.BookedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Contains(5, handler.RequestedPages);
        Assert.Contains("evt-5", handler.SharedEventIds);
    }

    [Fact]
    public async Task BookGamesAsync_PrefersClosestKickoff_WhenTeamsRepeatOnSameDay()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var earlyKickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(13, 0), DateTimeKind.Unspecified));
        var lateKickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(16, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-early", "Arsenal", "Chelsea", "England - Premier League", earlyKickoffUtc),
                    new SportyFixtureSpec("evt-late", "Arsenal", "Chelsea", "England - Premier League", lateKickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("CLOSEST"));
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                League = "England - Premier League",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = lateKickoffUtc
            }
        ]);

        Assert.True(result.Success);
        Assert.Single(handler.SharedEventIds);
        Assert.Equal("evt-late", handler.SharedEventIds[0]);
    }

    [Fact]
    public async Task BookGamesAsync_UsesPredictionIdContext_WhenPayloadFieldsAreStale()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffLocal = todayLocalDate.ToDateTime(new TimeOnly(17, 30), DateTimeKind.Unspecified);
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(kickoffLocal);

        var prediction = new Prediction
        {
            Id = 501,
            Date = todayLocalDate.ToString("dd-MM-yyyy"),
            Time = "17:30",
            MatchLocalDate = todayLocalDate,
            MatchLocalTime = TimeOnly.FromDateTime(kickoffLocal),
            MatchDateTime = kickoffUtc,
            FixtureKey = "fixture-501",
            League = "Spain - LaLiga",
            HomeTeam = "Barcelona",
            AwayTeam = "Valencia",
            PredictionCategory = "Over2.5Goals",
            PredictedOutcome = "Over 2.5",
            PredictionRunId = Guid.NewGuid(),
            RunLabel = "test",
            RunReason = "test"
        };
        context.Predictions.Add(prediction);
        await context.SaveChangesAsync();

        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-barca", "Barcelona", "Valencia", "Spain - LaLiga", kickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("PRED501"));
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                PredictionId = 501,
                HomeTeam = "Wrong Team",
                AwayTeam = "Wrong Opponent",
                League = "Wrong League",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = DateTimeProvider.ConvertLocalToUtc(kickoffLocal.AddHours(4))
            }
        ]);

        Assert.True(result.Success);
        Assert.Single(handler.SharedEventIds);
        Assert.Equal("evt-barca", handler.SharedEventIds[0]);
    }

    [Fact]
    public async Task BookGamesAsync_ReturnsPartialBookingCounts_WhenTomorrowSelectionIsSkipped()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var todayKickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(15, 0), DateTimeKind.Unspecified));
        var tomorrowKickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.AddDays(1).ToDateTime(new TimeOnly(15, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-today", "Kano Pillars", "Enyimba", "Nigeria - Premier League", todayKickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("PARTIAL1"));
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Kano Pillars",
                AwayTeam = "Enyimba",
                League = "Nigeria - Premier League",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = todayKickoffUtc
            },
            new BookingSelection
            {
                HomeTeam = "Remo Stars",
                AwayTeam = "Sunshine Stars",
                League = "Nigeria - Premier League",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = tomorrowKickoffUtc
            }
        ]);

        Assert.True(result.Success);
        Assert.Equal(1, result.BookedCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.Contains(result.Warnings, warning => warning.Contains("outside today's SportyBet card", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BookGamesAsync_SkipsAmbiguousLookalikesInsteadOfGuessing()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(14, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-a", "Alpha United", "Beta FC", "League A", kickoffUtc),
                    new SportyFixtureSpec("evt-b", "Alpha United", "Beta FC", "League B", kickoffUtc))
            });
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Alpha United",
                AwayTeam = "Beta",
                League = string.Empty,
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.False(result.Success);
        Assert.Equal(0, result.BookedCount);
        Assert.Contains(result.Warnings, warning => warning.Contains("ambiguous", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(handler.SharedEventIds);
    }

    [Fact]
    public async Task BookGamesAsync_ReturnsMarketUnavailableWarning_WhenFixtureLacksRequestedOutcome()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(19, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-under", "Inter", "Milan", "Italy - Serie A", kickoffUtc, IncludeTotals: false))
            });
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Inter",
                AwayTeam = "Milan",
                League = "Italy - Serie A",
                Market = "Under2.5",
                Prediction = "Under 2.5",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.False(result.Success);
        Assert.Equal(0, result.BookedCount);
        Assert.Contains(result.Warnings, warning => warning.Contains("market", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(handler.SharedEventIds);
    }


    [Fact]
    public async Task BookGamesAsync_MatchesPsgAlias_ForBttsSelection()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(20, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-psg", "Nice", "PSG", "France - Ligue 1", kickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("BTTSPSG"));
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Nice",
                AwayTeam = "Paris Saint-Germain",
                League = "France - Ligue 1",
                Market = "BTTS",
                Prediction = "BTTS",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(result.Success);
        Assert.Equal(1, result.BookedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Single(handler.SharedEventIds);
        Assert.Equal("evt-psg", handler.SharedEventIds[0]);
    }

    [Fact]
    public async Task BookGamesAsync_UsesNoConfidentMatchWarning_WhenOnlyLooseLookalikeExists()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(20, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-close", "Nice", "Marseille", "France - Ligue 1", kickoffUtc))
            });
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Nice",
                AwayTeam = "Paris Saint-Germain",
                League = "France - Ligue 1",
                Market = "BTTS",
                Prediction = "BTTS",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.False(result.Success);
        Assert.Equal(0, result.BookedCount);
        Assert.Contains(
            result.Warnings,
            warning => warning.Contains("no confident SportyBet fixture match found", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            result.Warnings,
            warning => warning.Contains("Closest candidate was Nice vs Marseille", StringComparison.OrdinalIgnoreCase));
        Assert.Single(result.UnresolvedSelections);
        Assert.Equal("evt-close", result.UnresolvedSelections[0].ClosestEventId);
    }

    [Fact]
    public async Task BookGamesAsync_UsesConfirmedEventId_WhenAutomaticMatchIsUncertain()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(20, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-close", "Nice", "Marseille", "France - Ligue 1", kickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("CONFIRMED"));
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Nice",
                AwayTeam = "Paris Saint-Germain",
                League = "France - Ligue 1",
                Market = "BTTS",
                Prediction = "BTTS",
                MatchDateTimeUtc = kickoffUtc,
                ConfirmedSportyBetEventId = "evt-close"
            }
        ]);

        Assert.True(result.Success);
        Assert.Equal(1, result.BookedCount);
        Assert.Empty(result.UnresolvedSelections);
        Assert.Equal(["evt-close"], handler.SharedEventIds);
    }

    [Fact]
    public async Task GetTodaySourceMarketFixturesAsync_ParsesOver25Odds_WhenSpecifierIsTwoFifty()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(18, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec(
                        "evt-ou",
                        "Over Home",
                        "Over Away",
                        "England - Premier League",
                        kickoffUtc,
                        TotalsSpecifier: "total=2.50"))
            });
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SportyBet:BaseUrl"] = "https://sporty.test",
                ["SportyBet:SoccerSportId"] = "sr:sport:1",
                ["SportyBet:Market1X2"] = "1",
                ["SportyBet:PricingPageSize"] = "100",
                ["SportyBet:PricingMaxPages"] = "1",
                ["SportyBet:PricingTimeoutSeconds"] = "30"
            })
            .Build();
        var service = new SportyBetBookingService(
            configuration,
            NullLogger<SportyBetBookingService>.Instance,
            new StubHttpClientFactory(handler),
            cache,
            context);

        var fixtures = await service.GetTodaySourceMarketFixturesAsync();

        var fixture = Assert.Single(fixtures);
        Assert.Equal("evt-ou", fixture.EventId);
        Assert.Equal(1.90, fixture.Over25Odds);
        Assert.Equal(2.05, fixture.Under25Odds);
    }

    [Fact]
    public async Task BookGamesAsync_BooksOver15Selection_Successfully()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(15, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-o15", "Manchester City", "Liverpool", "England - Premier League", kickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("O15SHARE"));
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Manchester City",
                AwayTeam = "Liverpool",
                League = "England - Premier League",
                Market = "Over1.5",
                Prediction = "Over 1.5",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(result.Success);
        Assert.Equal(1, result.BookedCount);
        Assert.Equal("O15SHARE", result.BookingCode);
        var selection = Assert.Single(handler.SharedSelections);
        Assert.Equal("evt-o15", selection.EventId);
        Assert.Equal("18", selection.MarketId);
        Assert.Equal("12", selection.OutcomeId);
        Assert.Equal("total=1.5", selection.Specifier);
    }

    [Fact]
    public async Task BookGamesAsync_BooksDoubleChanceSelections_Successfully()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(17, 30), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-dc1", "Real Madrid", "Barcelona", "Spain - LaLiga", kickoffUtc),
                    new SportyFixtureSpec("evt-dc2", "Juventus", "Inter Milan", "Italy - Serie A", kickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("DCSHARE"));
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Real Madrid",
                AwayTeam = "Barcelona",
                League = "Spain - LaLiga",
                Market = "DoubleChance",
                Prediction = "1X",
                MatchDateTimeUtc = kickoffUtc
            },
            new BookingSelection
            {
                HomeTeam = "Juventus",
                AwayTeam = "Inter Milan",
                League = "Italy - Serie A",
                Market = "DoubleChance",
                Prediction = "X2",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(result.Success);
        Assert.Equal(2, result.BookedCount);
        Assert.Equal(2, handler.SharedSelections.Count);

        var sel1 = handler.SharedSelections[0];
        Assert.Equal("evt-dc1", sel1.EventId);
        Assert.Equal("10", sel1.MarketId);
        Assert.Equal("9", sel1.OutcomeId); // 1X

        var sel2 = handler.SharedSelections[1];
        Assert.Equal("evt-dc2", sel2.EventId);
        Assert.Equal("10", sel2.MarketId);
        Assert.Equal("11", sel2.OutcomeId); // X2
    }

    [Fact]
    public async Task BookGamesAsync_BooksBttsNoSelection_Successfully()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(20, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-btts", "Atletico Madrid", "Getafe", "Spain - LaLiga", kickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("BTTSNO"));
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Atletico Madrid",
                AwayTeam = "Getafe",
                League = "Spain - LaLiga",
                Market = "BTTS",
                Prediction = "No BTTS",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(result.Success);
        Assert.Equal(1, result.BookedCount);
        var selection = Assert.Single(handler.SharedSelections);
        Assert.Equal("evt-btts", selection.EventId);
        Assert.Equal("29", selection.MarketId);
        Assert.Equal("76", selection.OutcomeId); // No
    }

    [Fact]
    public async Task GetTodaySourceMarketFixturesAsync_MapsOver15AndDoubleChanceOdds()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(19, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-odds", "Bayern Munich", "Dortmund", "Germany - Bundesliga", kickoffUtc))
            });
        var service = CreateService(context, cache, handler);

        var fixtures = await service.GetTodaySourceMarketFixturesAsync();

        var fixture = Assert.Single(fixtures);
        Assert.Equal("evt-odds", fixture.EventId);
        Assert.Equal(1.25, fixture.Over15Odds);
        Assert.Equal(3.80, fixture.Under15Odds);
        Assert.Equal(1.35, fixture.DoubleChance1XOdds);
        Assert.Equal(1.55, fixture.DoubleChanceX2Odds);
        Assert.Equal(2.00, fixture.BttsNoOdds);
    }

    [Fact]
    public async Task BookGamesAsync_RetriesPageWhenSportyBetReturnsHttp200WithoutData_AndBooksPage2Fixture()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(17, 45), DateTimeKind.Unspecified));
        var page2Attempts = 0;
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-p1", "Willem II Tilburg", "Feyenoord", "Netherlands - Eredivisie", kickoffUtc)),
                [2] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-p2", "ASO Chlef", "Olympique Akbou", "Algeria - Ligue 1", kickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("RETRY2"),
            pageResponder: (page, defaultBody) =>
            {
                if (page == 2 && ++page2Attempts == 1)
                {
                    return """{"bizCode":19003,"isAvailable":false,"message":"Too many requests"}""";
                }

                return defaultBody;
            });
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "ASO Chlef",
                AwayTeam = "Olympique Akbou",
                League = "Algeria - Ligue 1",
                Market = "1X2",
                Prediction = "Draw",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(result.Success);
        Assert.Equal(1, result.BookedCount);
        Assert.Equal("RETRY2", result.BookingCode);
        Assert.Equal(2, page2Attempts);
        Assert.Contains("evt-p2", handler.SharedEventIds);
    }

    [Fact]
    public async Task BookGamesAsync_MatchesSingleCharacterTransliteration_NicosiaVsNikosia()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(17, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-cyprus", "APOEL Nikosia", "Olympiakos Nicosia", "Cyprus - 1st Division", kickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("CYPRUS"));
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "APOEL Nicosia",
                AwayTeam = "Olympiakos Nicosia",
                League = "Cyprus - 1st Division",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(result.Success);
        Assert.Equal(1, result.BookedCount);
        Assert.Equal("CYPRUS", result.BookingCode);
        Assert.Contains("evt-cyprus", handler.SharedEventIds);
    }

    [Fact]
    public async Task BookGamesAsync_On19411RateLimit_StopsWithoutRetryingAndResumesFromPage2OnNextCall()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(17, 45), DateTimeKind.Unspecified));
        var page2Hits = 0;
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-p1", "TSV Hartberg", "Grazer AK 1902", "Austria - Bundesliga", kickoffUtc)),
                [2] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-p2", "APOEL Nikosia", "Olympiakos Nicosia", "Cyprus - 1st Division", kickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("RESUME2"),
            pageResponder: (page, defaultBody) =>
            {
                if (page == 2 && ++page2Hits == 1)
                {
                    return """{"bizCode":19411,"innerMsg":"Rate Limit Exceeded","message":"Rate limit exceeded. Please try again later."}""";
                }

                return defaultBody;
            });
        var service = CreateService(context, cache, handler);

        // First call: Page 1 succeeds & is cached, Page 2 hits 19411 -> must NOT tight-retry Page 2.
        var firstResult = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Hartberg",
                AwayTeam = "Grazer AK",
                League = "Austria - Bundesliga",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            },
            new BookingSelection
            {
                HomeTeam = "APOEL Nicosia",
                AwayTeam = "Olympiakos Nicosia",
                League = "Cyprus - 1st Division",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(firstResult.Success);
        Assert.Equal(1, firstResult.BookedCount);
        Assert.Equal(1, page2Hits);
        Assert.Equal([1, 2], handler.RequestedPages);

        // Second call (after cooldown expires): must skip cached Page 1 and start directly at Page 2!
        handler.RequestedPages.Clear();
        handler.SharedEventIds.Clear();

        var secondResult = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Hartberg",
                AwayTeam = "Grazer AK",
                League = "Austria - Bundesliga",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            },
            new BookingSelection
            {
                HomeTeam = "APOEL Nicosia",
                AwayTeam = "Olympiakos Nicosia",
                League = "Cyprus - 1st Division",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(secondResult.Success);
        Assert.Equal(2, secondResult.BookedCount);
        Assert.Equal([2], handler.RequestedPages);
        Assert.Contains("evt-p1", handler.SharedEventIds);
        Assert.Contains("evt-p2", handler.SharedEventIds);
    }

    [Fact]
    public async Task BookGamesAsync_FallsBackToSportListAndPcEvents_WhenPage2Hits19411RateLimit()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(17, 0), DateTimeKind.Unspecified));
        var sportListJson = JsonSerializer.Serialize(new
        {
            bizCode = 10000,
            data = new[]
            {
                new
                {
                    id = "sr:sport:1",
                    name = "Football",
                    categories = new[]
                    {
                        new
                        {
                            id = "sr:category:102",
                            name = "Cyprus",
                            tournaments = new[] { new { id = "sr:tournament:171", name = "1st Division", eventSize = 2 } }
                        },
                        new
                        {
                            id = "sr:category:304",
                            name = "Algeria",
                            tournaments = new[] { new { id = "sr:tournament:841", name = "Ligue 1", eventSize = 1 } }
                        }
                    }
                }
            }
        });
        var pcEventsJson = JsonSerializer.Serialize(new
        {
            bizCode = 10000,
            data = new[]
            {
                new
                {
                    id = "sr:tournament:171",
                    name = "1st Division",
                    events = BuildEventObjects(
                        new SportyFixtureSpec("evt-apoel", "APOEL Nikosia", "Olympiakos Nicosia", "Cyprus - 1st Division", kickoffUtc))
                },
                new
                {
                    id = "sr:tournament:841",
                    name = "Ligue 1",
                    events = BuildEventObjects(
                        new SportyFixtureSpec("evt-chlef", "ASO Chlef", "Olympique Akbou", "Algeria - Ligue 1", kickoffUtc))
                }
            }
        });
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-p1", "TSV Hartberg", "Grazer AK 1902", "Austria - Bundesliga", kickoffUtc)),
                [2] = """{"bizCode":19411,"innerMsg":"Rate Limit Exceeded","message":"Rate limit exceeded."}"""
            },
            bookingResponse: BuildBookingShareResponse("TARGETED3"),
            sportListResponse: sportListJson,
            pcEventsResponse: pcEventsJson);
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "Hartberg",
                AwayTeam = "Grazer AK",
                League = "Austria - Bundesliga",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            },
            new BookingSelection
            {
                HomeTeam = "APOEL Nicosia",
                AwayTeam = "Olympiakos Nicosia",
                League = "Cyprus - 1st Division",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            },
            new BookingSelection
            {
                HomeTeam = "ASO Chlef",
                AwayTeam = "Olympique Akbou",
                League = "Algeria - Ligue 1",
                Market = "1X2",
                Prediction = "Draw",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(result.Success);
        Assert.Equal(3, result.BookedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal("TARGETED3", result.BookingCode);
        Assert.Contains("evt-p1", handler.SharedEventIds);
        Assert.Contains("evt-apoel", handler.SharedEventIds);
        Assert.Contains("evt-chlef", handler.SharedEventIds);
        Assert.Contains("sr:tournament:171", handler.RequestedPcEventTournaments);
        Assert.Contains("sr:tournament:841", handler.RequestedPcEventTournaments);
    }

    [Fact]
    public async Task BookGamesAsync_PrefersTargetedPcEventsBeforeUpcomingPagination_SkippingPcUpcomingEventsWhenAllSelectionsResolve()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(17, 0), DateTimeKind.Unspecified));
        var sportListJson = JsonSerializer.Serialize(new
        {
            bizCode = 10000,
            data = new[]
            {
                new
                {
                    id = "sr:sport:1",
                    name = "Football",
                    categories = new[]
                    {
                        new
                        {
                            id = "sr:category:102",
                            name = "Cyprus",
                            tournaments = new[]
                            {
                                new { id = "sr:tournament:171", name = "1st Division", eventSize = 2 },
                                new { id = "sr:tournament:999", name = "2nd Division", eventSize = 4 }
                            }
                        },
                        new
                        {
                            id = "sr:category:304",
                            name = "Algeria",
                            tournaments = new[]
                            {
                                new { id = "sr:tournament:841", name = "Ligue 1", eventSize = 1 },
                                new { id = "sr:tournament:842", name = "Ligue 2", eventSize = 3 }
                            }
                        }
                    }
                }
            }
        });
        var pcEventsJson = JsonSerializer.Serialize(new
        {
            bizCode = 10000,
            data = new[]
            {
                new
                {
                    id = "sr:tournament:171",
                    name = "1st Division",
                    events = BuildEventObjects(
                        new SportyFixtureSpec("evt-apoel", "APOEL Nikosia", "Olympiakos Nicosia", "Cyprus - 1st Division", kickoffUtc))
                },
                new
                {
                    id = "sr:tournament:841",
                    name = "Ligue 1",
                    events = BuildEventObjects(
                        new SportyFixtureSpec("evt-chlef", "ASO Chlef", "Olympique Akbou", "Algeria - Ligue 1", kickoffUtc))
                }
            }
        });
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = """{"bizCode":19411,"innerMsg":"Rate Limit Exceeded","message":"Rate limit exceeded."}"""
            },
            bookingResponse: BuildBookingShareResponse("DIRECT2"),
            sportListResponse: sportListJson,
            pcEventsResponse: pcEventsJson);
        var service = CreateService(context, cache, handler);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "APOEL Nicosia",
                AwayTeam = "Olympiakos Nicosia",
                League = "Cyprus - 1st Division",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            },
            new BookingSelection
            {
                HomeTeam = "ASO Chlef",
                AwayTeam = "Olympique Akbou",
                League = "Algeria - Ligue 1",
                Market = "1X2",
                Prediction = "Draw",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(result.Success);
        Assert.Equal(2, result.BookedCount);
        Assert.Equal("DIRECT2", result.BookingCode);
        Assert.Empty(handler.RequestedPages);
        Assert.Equal(["sr:tournament:171", "sr:tournament:841"], handler.RequestedPcEventTournaments);
        Assert.Contains("evt-apoel", handler.SharedEventIds);
        Assert.Contains("evt-chlef", handler.SharedEventIds);
    }

    [Fact]
    public async Task BookGamesAsync_DoesNotCallPcUpcomingEvents_WhenTargetedPcEventsHits19411RateLimit()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(17, 0), DateTimeKind.Unspecified));
        var sportListJson = JsonSerializer.Serialize(new
        {
            bizCode = 10000,
            data = new[]
            {
                new
                {
                    id = "sr:sport:1",
                    name = "Football",
                    categories = new[]
                    {
                        new
                        {
                            id = "sr:category:102",
                            name = "Cyprus",
                            tournaments = new[] { new { id = "sr:tournament:171", name = "1st Division", eventSize = 2 } }
                        }
                    }
                }
            }
        });
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse()
            },
            sportListResponse: sportListJson,
            pcEventsResponse: """{"bizCode":19411,"innerMsg":"Rate Limit Exceeded","message":"Rate limit exceeded."}""");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SportyBet:BaseUrl"] = "https://sporty.test",
                ["SportyBet:SoccerSportId"] = "sr:sport:1",
                ["SportyBet:Market1X2"] = "1",
                ["SportyBet:PageDelayMs"] = "0",
                ["SportyBet:RetryDelayMs"] = "0",
                ["SportyBet:RateLimitCooldownSeconds"] = "90"
            })
            .Build();
        var service = new SportyBetBookingService(
            configuration,
            NullLogger<SportyBetBookingService>.Instance,
            new StubHttpClientFactory(handler),
            cache,
            context);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "APOEL Nicosia",
                AwayTeam = "Olympiakos Nicosia",
                League = "Cyprus - 1st Division",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.False(result.Success);
        Assert.Empty(handler.RequestedPages);
        Assert.Contains("rate-limiting", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetTodaySourceMarketFixturesAsync_PacesBackgroundPricingToOneLivePagePerCall_AndResumesNextPageOnNextCall()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(18, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-p1", "Arsenal", "Chelsea", "England - Premier League", kickoffUtc)),
                [2] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-p2", "APOEL Nikosia", "Olympiakos Nicosia", "Cyprus - 1st Division", kickoffUtc))
            });
        var service = CreateService(context, cache, handler);

        var firstPass = await service.GetTodaySourceMarketFixturesAsync();
        Assert.Equal([1], handler.RequestedPages);
        Assert.Single(firstPass);
        Assert.Equal("evt-p1", firstPass[0].EventId);

        handler.RequestedPages.Clear();

        var secondPass = await service.GetTodaySourceMarketFixturesAsync();
        Assert.Equal([2], handler.RequestedPages);
        Assert.Equal(2, secondPass.Count);
        Assert.Contains(secondPass, f => f.EventId == "evt-p1");
        Assert.Contains(secondPass, f => f.EventId == "evt-p2");
    }

    [Fact]
    public async Task BookGamesAsync_RehydratesFixturesFromPersistentDbCache_AfterMemoryCacheWipe()
    {
        await using var context = CreateContext();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(19, 0), DateTimeKind.Unspecified));

        // First call populates both memory cache and PostgreSQL L2 cache.
        var initialCache = CreateCache();
        var initialHandler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse(
                    new SportyFixtureSpec("evt-persisted", "APOEL Nikosia", "Olympiakos Nicosia", "Cyprus - 1st Division", kickoffUtc))
            },
            bookingResponse: BuildBookingShareResponse("PERSIST1"));
        var initialService = CreateService(context, initialCache, initialHandler);

        var firstResult = await initialService.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "APOEL Nicosia",
                AwayTeam = "Olympiakos Nicosia",
                League = "Cyprus - 1st Division",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);
        Assert.True(firstResult.Success);
        Assert.Equal("PERSIST1", firstResult.BookingCode);

        // Simulate a Railway redeploy: fresh empty in-memory cache + 19411 on live factsCenter.
        var coldMemoryCache = CreateCache();
        var restartHandler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = """{"bizCode":19411,"innerMsg":"Rate Limit Exceeded","message":"Rate limit exceeded."}"""
            },
            bookingResponse: BuildBookingShareResponse("PERSIST2"));
        var restartedService = CreateService(context, coldMemoryCache, restartHandler);

        var secondResult = await restartedService.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "APOEL Nicosia",
                AwayTeam = "Olympiakos Nicosia",
                League = "Cyprus - 1st Division",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.True(secondResult.Success);
        Assert.Equal(1, secondResult.BookedCount);
        Assert.Equal("PERSIST2", secondResult.BookingCode);
        Assert.Empty(restartHandler.RequestedPages);
        Assert.Contains("evt-persisted", restartHandler.SharedEventIds);
    }

    [Fact]
    public async Task BookGamesAsync_StopsImmediatelyWithoutCallingPcUpcomingEvents_WhenSportListHits19411()
    {
        await using var context = CreateContext();
        var cache = CreateCache();
        var todayLocalDate = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTimeProvider.ConvertLocalToUtc(todayLocalDate.ToDateTime(new TimeOnly(19, 0), DateTimeKind.Unspecified));
        var handler = new SportyBetTestHandler(
            upcomingPages: new Dictionary<int, string>
            {
                [1] = BuildUpcomingResponse()
            },
            sportListResponse: """{"bizCode":19411,"innerMsg":"Rate Limit Exceeded","message":"Rate limit exceeded."}""");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SportyBet:BaseUrl"] = "https://sporty.test",
                ["SportyBet:SoccerSportId"] = "sr:sport:1",
                ["SportyBet:Market1X2"] = "1",
                ["SportyBet:PageDelayMs"] = "0",
                ["SportyBet:RetryDelayMs"] = "0",
                ["SportyBet:RateLimitCooldownSeconds"] = "90"
            })
            .Build();
        var service = new SportyBetBookingService(
            configuration,
            NullLogger<SportyBetBookingService>.Instance,
            new StubHttpClientFactory(handler),
            cache,
            context);

        var result = await service.BookGamesAsync(
        [
            new BookingSelection
            {
                HomeTeam = "APOEL Nicosia",
                AwayTeam = "Olympiakos Nicosia",
                League = "Cyprus - 1st Division",
                Market = "1X2",
                Prediction = "Home Win",
                MatchDateTimeUtc = kickoffUtc
            }
        ]);

        Assert.False(result.Success);
        Assert.Empty(handler.RequestedPages);
        Assert.Contains("rate-limiting", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static SportyBetBookingService CreateService(
        ApplicationDbContext context,
        IDistributedCache cache,
        SportyBetTestHandler handler)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SportyBet:BaseUrl"] = "https://sporty.test",
                ["SportyBet:SoccerSportId"] = "sr:sport:1",
                ["SportyBet:Market1X2"] = "1",
                ["SportyBet:BookingPageSize"] = "100",
                ["SportyBet:BookingMaxPages"] = "10",
                ["SportyBet:BookingTimeoutSeconds"] = "60",
                ["SportyBet:PricingPageSize"] = "100",
                ["SportyBet:PricingMaxPages"] = "2",
                ["SportyBet:PricingTimeoutSeconds"] = "30",
                ["SportyBet:PageDelayMs"] = "0",
                ["SportyBet:RetryDelayMs"] = "0",
                ["SportyBet:RateLimitCooldownSeconds"] = "0"
            })
            .Build();

        return new SportyBetBookingService(
            configuration,
            NullLogger<SportyBetBookingService>.Instance,
            new StubHttpClientFactory(handler),
            cache,
            context);
    }

    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        return new ApplicationDbContext(options);
    }

    private static IDistributedCache CreateCache()
    {
        return new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
    }

    private static string BuildUpcomingResponse(params SportyFixtureSpec[] fixtures)
    {
        var events = BuildEventObjects(fixtures);

        return JsonSerializer.Serialize(new
        {
            data = new
            {
                tournaments = new[]
                {
                    new
                    {
                        events
                    }
                }
            }
        });
    }

    private static object[] BuildEventObjects(params SportyFixtureSpec[] fixtures)
    {
        return fixtures.Select(fixture =>
        {
            var (country, tournament) = SplitLeague(fixture.League);

            return (object)new
            {
                eventId = fixture.EventId,
                homeTeamName = fixture.HomeTeam,
                awayTeamName = fixture.AwayTeam,
                estimateStartTime = fixture.MatchTimeUtc.HasValue
                    ? new DateTimeOffset(fixture.MatchTimeUtc.Value).ToUnixTimeMilliseconds()
                    : (long?)null,
                sport = new
                {
                    category = new
                    {
                        name = country,
                        tournament = new
                        {
                            name = tournament
                        }
                    }
                },
                markets = BuildMarkets(fixture)
            };
        }).ToArray();
    }

    private static object[] BuildMarkets(SportyFixtureSpec fixture)
    {
        var markets = new List<object>();

        if (fixture.Include1X2)
        {
            markets.Add(new
            {
                id = "1",
                outcomes = new[]
                {
                    new { id = "1", desc = "Home", probability = "0.40", odds = "2.50" },
                    new { id = "2", desc = "Draw", probability = "0.30", odds = "3.10" },
                    new { id = "3", desc = "Away", probability = "0.30", odds = "3.00" }
                }
            });
        }

        if (fixture.IncludeTotals)
        {
            markets.Add(new
            {
                id = "18",
                specifier = fixture.TotalsSpecifier,
                outcomes = new[]
                {
                    new { id = "12", desc = "Over 2.5", probability = "0.52", odds = "1.90" },
                    new { id = "13", desc = "Under 2.5", probability = "0.48", odds = "2.05" }
                }
            });
        }

        if (fixture.IncludeBtts)
        {
            markets.Add(new
            {
                id = "29",
                outcomes = new[]
                {
                    new { id = "74", desc = "Yes", probability = "0.51", odds = "1.95" },
                    new { id = "76", desc = "No", probability = "0.49", odds = "2.00" }
                }
            });
        }

        if (fixture.IncludeDoubleChance)
        {
            markets.Add(new
            {
                id = "10",
                outcomes = new[]
                {
                    new { id = "9", desc = "1X", probability = "0.70", odds = "1.35" },
                    new { id = "11", desc = "X2", probability = "0.60", odds = "1.55" },
                    new { id = "10", desc = "12", probability = "0.70", odds = "1.35" }
                }
            });
        }

        if (fixture.IncludeOver15)
        {
            markets.Add(new
            {
                id = "18",
                specifier = "total=1.5",
                outcomes = new[]
                {
                    new { id = "12", desc = "Over 1.5", probability = "0.80", odds = "1.25" },
                    new { id = "13", desc = "Under 1.5", probability = "0.20", odds = "3.80" }
                }
            });
        }

        return markets.ToArray();
    }

    private static string BuildBookingShareResponse(string shareCode)
    {
        return JsonSerializer.Serialize(new
        {
            data = new
            {
                shareCode,
                shareURL = $"https://sporty.test/share/{shareCode}"
            }
        });
    }

    private static (string Country, string Tournament) SplitLeague(string league)
    {
        var parts = league.Split(" - ", 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2 ? (parts[0], parts[1]) : (league, "League");
    }

    private sealed record SportyFixtureSpec(
        string EventId,
        string HomeTeam,
        string AwayTeam,
        string League,
        DateTime? MatchTimeUtc,
        bool Include1X2 = true,
        bool IncludeTotals = true,
        bool IncludeBtts = true,
        string TotalsSpecifier = "total=2.5",
        bool IncludeDoubleChance = true,
        bool IncludeOver15 = true);

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class SportyBetTestHandler : HttpMessageHandler
    {
        private readonly IReadOnlyDictionary<int, string> _upcomingPages;
        private readonly string? _bookingResponse;
        private readonly Func<int, string, string>? _pageResponder;
        private readonly string? _sportListResponse;
        private readonly string? _pcEventsResponse;

        public SportyBetTestHandler(
            IReadOnlyDictionary<int, string>? upcomingPages = null,
            string? bookingResponse = null,
            Func<int, string, string>? pageResponder = null,
            string? sportListResponse = null,
            string? pcEventsResponse = null)
        {
            _upcomingPages = upcomingPages ?? new Dictionary<int, string>();
            _bookingResponse = bookingResponse;
            _pageResponder = pageResponder;
            _sportListResponse = sportListResponse;
            _pcEventsResponse = pcEventsResponse;
        }

        public List<int> RequestedPages { get; } = [];
        public List<string> SharedEventIds { get; } = [];
        public List<string> RequestedPcEventTournaments { get; } = [];
        public List<(string EventId, string MarketId, string OutcomeId, string? Specifier)> SharedSelections { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (request.Method == HttpMethod.Get && path.Contains("pcUpcomingEvents", StringComparison.Ordinal))
            {
                var pageNum = ParseIntQueryValue(request.RequestUri?.Query, "pageNum");
                RequestedPages.Add(pageNum);
                var body = _upcomingPages.TryGetValue(pageNum, out var response)
                    ? response
                    : BuildUpcomingResponse();
                if (_pageResponder is not null)
                {
                    body = _pageResponder(pageNum, body);
                }

                return CreateJsonResponse(body);
            }

            if (request.Method == HttpMethod.Get && path.Contains("sportList", StringComparison.Ordinal) && _sportListResponse is not null)
            {
                return CreateJsonResponse(_sportListResponse);
            }

            if (request.Method == HttpMethod.Post && path.Contains("pcEvents", StringComparison.Ordinal) && _pcEventsResponse is not null)
            {
                var payload = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var document = JsonDocument.Parse(payload);
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("tournamentId", out var tGroups))
                    {
                        foreach (var group in tGroups.EnumerateArray())
                        {
                            foreach (var tid in group.EnumerateArray())
                            {
                                var id = tid.GetString();
                                if (!string.IsNullOrWhiteSpace(id))
                                {
                                    RequestedPcEventTournaments.Add(id);
                                }
                            }
                        }
                    }
                }

                return CreateJsonResponse(_pcEventsResponse);
            }

            if (request.Method == HttpMethod.Post && path.Contains("orders/share", StringComparison.Ordinal))
            {
                var payload = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var document = JsonDocument.Parse(payload);
                foreach (var s in document.RootElement.GetProperty("selections").EnumerateArray())
                {
                    var eid = s.GetProperty("eventId").GetString() ?? string.Empty;
                    var mid = s.GetProperty("marketId").GetString() ?? string.Empty;
                    var oid = s.GetProperty("outcomeId").GetString() ?? string.Empty;
                    var spec = s.TryGetProperty("specifier", out var sp) ? sp.GetString() : null;
                    SharedEventIds.Add(eid);
                    SharedSelections.Add((eid, mid, oid, spec));
                }

                return CreateJsonResponse(_bookingResponse ?? BuildBookingShareResponse("DEFAULT"));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }

        private static HttpResponseMessage CreateJsonResponse(string body)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }

        private static int ParseIntQueryValue(string? query, string key)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return 0;
            }

            var trimmed = query.TrimStart('?');
            foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 2 &&
                    string.Equals(parts[0], key, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(Uri.UnescapeDataString(parts[1]), out var value))
                {
                    return value;
                }
            }

            return 0;
        }
    }
}
