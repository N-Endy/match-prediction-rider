using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MatchPredictor.Infrastructure.Configuration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Caching.Memory;

namespace MatchPredictor.Web.Filters;

/// <summary>
/// Secures private owner-only surfaces (e.g. /Admin/Selections).
/// Requests without a valid passkey query parameter or active auth cookie return HTTP 404 (Not Found),
/// ensuring the page is completely invisible to public users, crawlers, and scrapers.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class PrivateSelectionsAuthAttribute : Attribute, IAsyncAuthorizationFilter
{
    public const string CookieName = "mp_selections_auth";
    public const string QueryKeyName = "key";
    public static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(60);
    private const string ProtectorPurpose = "MatchPredictor.Web.PrivateSelections.AuthTicket.v1";
    private const int MaxFailedAttemptsPerWindow = 10;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var httpContext = context.HttpContext;
        var configuration = httpContext.RequestServices.GetRequiredService<IConfiguration>();
        var dataProtection = httpContext.RequestServices.GetRequiredService<IDataProtectionProvider>();
        var memoryCache = httpContext.RequestServices.GetService<IMemoryCache>();
        var protector = dataProtection.CreateProtector(ProtectorPurpose);

        var configuredPasskey = configuration.GetSelectionsPasskey();
        if (string.IsNullOrWhiteSpace(configuredPasskey))
        {
            // If passkey is not configured in environment or appsettings, fail closed with 404.
            context.Result = new NotFoundResult();
            return;
        }

        // 1. Check if passkey was supplied via query string
        if (httpContext.Request.Query.TryGetValue(QueryKeyName, out var providedKeyValues))
        {
            var throttleKey = BuildFailureThrottleKey(httpContext);
            if (memoryCache is not null &&
                memoryCache.TryGetValue(throttleKey, out int failedAttempts) &&
                failedAttempts >= MaxFailedAttemptsPerWindow)
            {
                context.Result = new NotFoundResult();
                return;
            }

            var providedKey = providedKeyValues.ToString();
            if (FixedTimeEquals(providedKey, configuredPasskey))
            {
                memoryCache?.Remove(throttleKey);

                // Set 60-day encrypted, UA-bound cookie
                SetAuthCookie(httpContext, protector);

                // Redirect to the same path without the ?key= parameter to keep browser history clean
                var cleanPath = httpContext.Request.Path;
                var queryDictionary = httpContext.Request.Query
                    .Where(kvp => !string.Equals(kvp.Key, QueryKeyName, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                var queryString = queryDictionary.Count > 0
                    ? QueryString.Create(queryDictionary).ToUriComponent()
                    : string.Empty;

                var redirectUrl = $"{cleanPath}{queryString}";
                context.Result = new RedirectResult(redirectUrl);
                return;
            }

            if (memoryCache is not null)
            {
                var nextCount = (memoryCache.TryGetValue(throttleKey, out int current) ? current : 0) + 1;
                memoryCache.Set(throttleKey, nextCount, FailureWindow);
            }

            // Key was supplied but invalid - return 404 immediately
            context.Result = new NotFoundResult();
            return;
        }

        // 2. Check if valid encrypted cookie exists
        if (httpContext.Request.Cookies.TryGetValue(CookieName, out var cookieValue) &&
            !string.IsNullOrWhiteSpace(cookieValue))
        {
            if (TryValidateTicket(cookieValue, protector, httpContext))
            {
                // Authenticated successfully; allow pipeline to proceed
                return;
            }
        }

        // 3. Neither valid key nor valid cookie: invisible 404
        context.Result = new NotFoundResult();
    }

    public static void ClearAuthCookie(HttpContext httpContext)
    {
        httpContext.Response.Cookies.Delete(CookieName, new CookieOptions
        {
            HttpOnly = true,
            Secure = httpContext.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            IsEssential = true
        });
    }

    private static void SetAuthCookie(HttpContext httpContext, IDataProtector protector)
    {
        var expiresAtUtc = DateTimeOffset.UtcNow.Add(CookieLifetime);
        var uaHash = HashUserAgent(httpContext);
        var payload = new AuthTicketPayload(expiresAtUtc, Guid.NewGuid().ToString("N"), uaHash);
        var protectedTicket = protector.Protect(JsonSerializer.Serialize(payload));

        httpContext.Response.Cookies.Append(
            CookieName,
            protectedTicket,
            new CookieOptions
            {
                Expires = expiresAtUtc.UtcDateTime,
                HttpOnly = true,
                Secure = httpContext.Request.IsHttps,
                SameSite = SameSiteMode.Strict,
                IsEssential = true
            });
    }

    private static bool TryValidateTicket(string protectedTicket, IDataProtector protector, HttpContext httpContext)
    {
        try
        {
            var json = protector.Unprotect(protectedTicket);
            var payload = JsonSerializer.Deserialize<AuthTicketPayload>(json);
            if (payload is null || payload.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(payload.UserAgentHash))
            {
                var currentHash = HashUserAgent(httpContext);
                if (!FixedTimeEquals(payload.UserAgentHash, currentHash))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string HashUserAgent(HttpContext httpContext)
    {
        var ua = httpContext.Request.Headers.UserAgent.ToString().Trim();
        if (string.IsNullOrEmpty(ua))
        {
            return string.Empty;
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(ua));
        return Convert.ToHexString(bytes);
    }

    private static string BuildFailureThrottleKey(HttpContext httpContext)
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return $"private-selections:auth-fail:{ip}";
    }

    private static bool FixedTimeEquals(string provided, string expected)
    {
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    private sealed record AuthTicketPayload(DateTimeOffset ExpiresAtUtc, string Nonce, string? UserAgentHash = null);
}
