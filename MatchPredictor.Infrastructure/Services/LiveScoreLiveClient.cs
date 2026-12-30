using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services;

/// <summary>
/// Lightweight client for LiveScore's public JSON scoreboard feed with circuit-breaker
/// backoff (3 failures -> 5 min, 6+ -> 15 min) and automatic fallback from live-only to date feed.
/// </summary>
public sealed class LiveScoreLiveClient : ILiveScoreLiveClient
{
    public const string HttpClientName = "LiveScore";
    private const int FailuresBeforeFirstOpen = 3;
    private const int FailuresBeforeExtendedOpen = 6;
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ExtendedBackoff = TimeSpan.FromMinutes(15);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LiveScoreLiveClient> _logger;

    private readonly object _breakerLock = new();
    private int _consecutiveFailures;
    private DateTime? _circuitOpenUntilUtc;
    private bool _liveEndpointUnsupported;

    public LiveScoreLiveClient(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<LiveScoreLiveClient> logger,
        TimeProvider? timeProvider = null)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<LiveFeedFetchResult> FetchLiveStatesAsync(
        bool includeYesterdayUtc,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        lock (_breakerLock)
        {
            if (_circuitOpenUntilUtc.HasValue && nowUtc < _circuitOpenUntilUtc.Value)
            {
                return new LiveFeedFetchResult(
                    false,
                    [],
                    $"LiveScore circuit breaker open until {_circuitOpenUntilUtc.Value:HH:mm:ss} UTC.",
                    CircuitBreakerOpen: true);
            }
        }

        var baseUrl = (_configuration["ScrapingValues:LiveScoreBaseUrl"] ?? "https://prod-public-api.livescore.com").TrimEnd('/');
        var client = _httpClientFactory.CreateClient(HttpClientName);

        try
        {
            var merged = new Dictionary<string, LiveScoreEventState>(StringComparer.OrdinalIgnoreCase);

            // Prefer the smaller live-only feed when available unless yesterday's finished fixtures are needed
            if (!_liveEndpointUnsupported && !includeYesterdayUtc)
            {
                var liveUrl = $"{baseUrl}/v1/api/app/live/soccer/0?countryCode=GB&locale=en";
                using var liveResp = await client.GetAsync(liveUrl, cancellationToken);
                if (liveResp.IsSuccessStatusCode)
                {
                    var liveJson = await liveResp.Content.ReadAsStringAsync(cancellationToken);
                    var liveStates = LiveScoreFeedParser.ParseLiveStates(liveJson);
                    foreach (var s in liveStates)
                    {
                        var key = !string.IsNullOrWhiteSpace(s.EventId) ? s.EventId : $"{s.HomeTeam}|{s.AwayTeam}|{s.KickoffUtc:O}";
                        merged[key] = s;
                    }

                    // If the live-only endpoint returned events, we are done in a single small request.
                    if (merged.Count > 0)
                    {
                        RecordSuccess();
                        return new LiveFeedFetchResult(true, merged.Values.ToList());
                    }
                }
                else if ((int)liveResp.StatusCode is 404 or 410)
                {
                    _liveEndpointUnsupported = true;
                }
            }

            // Fallback (or includeYesterdayUtc): date feed(s)
            var utcToday = DateOnly.FromDateTime(nowUtc);
            var dates = includeYesterdayUtc
                ? new[] { utcToday.AddDays(-1), utcToday }
                : new[] { utcToday };

            var anySuccess = false;
            string? lastError = null;

            foreach (var date in dates)
            {
                var dateUrl = $"{baseUrl}/v1/api/app/date/soccer/{date:yyyyMMdd}/0?countryCode=GB&locale=en";
                using var resp = await client.GetAsync(dateUrl, cancellationToken);
                if (!resp.IsSuccessStatusCode)
                {
                    lastError = $"HTTP {(int)resp.StatusCode} from LiveScore date feed ({date:yyyy-MM-dd}).";
                    _logger.LogWarning("{Error}", lastError);
                    continue;
                }

                anySuccess = true;
                var json = await resp.Content.ReadAsStringAsync(cancellationToken);
                foreach (var s in LiveScoreFeedParser.ParseLiveStates(json))
                {
                    var key = !string.IsNullOrWhiteSpace(s.EventId) ? s.EventId : $"{s.HomeTeam}|{s.AwayTeam}|{s.KickoffUtc:O}";
                    merged[key] = s;
                }
            }

            if (anySuccess)
            {
                RecordSuccess();
                return new LiveFeedFetchResult(true, merged.Values.ToList());
            }

            var opened = RecordFailure(nowUtc);
            return new LiveFeedFetchResult(false, [], lastError ?? "LiveScore feed failed.", opened);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LiveScore live feed request failed.");
            var opened = RecordFailure(nowUtc);
            return new LiveFeedFetchResult(false, [], ex.Message, opened);
        }
    }

    private void RecordSuccess()
    {
        lock (_breakerLock)
        {
            _consecutiveFailures = 0;
            _circuitOpenUntilUtc = null;
        }
    }

    private bool RecordFailure(DateTime nowUtc)
    {
        lock (_breakerLock)
        {
            _consecutiveFailures++;
            if (_consecutiveFailures >= FailuresBeforeExtendedOpen)
            {
                _circuitOpenUntilUtc = nowUtc + ExtendedBackoff;
                return true;
            }

            if (_consecutiveFailures >= FailuresBeforeFirstOpen)
            {
                _circuitOpenUntilUtc = nowUtc + FirstBackoff;
                return true;
            }

            return false;
        }
    }
}
