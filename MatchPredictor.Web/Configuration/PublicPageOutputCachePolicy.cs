using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Primitives;

namespace MatchPredictor.Web.Configuration;

/// <summary>
/// Safe output-cache policy for public read-only Razor Pages and sitemap endpoints.
/// Never caches authenticated/admin operator views, non-GET requests, non-200 responses,
/// or responses that emit Set-Cookie headers (such as first-visit tracking cookies).
/// </summary>
public sealed class PublicPageOutputCachePolicy : IOutputCachePolicy
{
    public const string PolicyName = "PublicPage";
    public const string SitemapPolicyName = "Sitemap";

    private readonly TimeSpan _expiration;

    public PublicPageOutputCachePolicy(TimeSpan expiration)
    {
        _expiration = expiration;
    }

    ValueTask IOutputCachePolicy.CacheRequestAsync(OutputCacheContext context, CancellationToken cancellationToken)
    {
        var httpContext = context.HttpContext;
        var request = httpContext.Request;

        var isCacheableMethod = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        var isAdminOrAuthenticated =
            httpContext.IsAdminOperator() ||
            request.Cookies.ContainsKey(AdminOperatorKeys.AuthCookieName) ||
            !StringValues.IsNullOrEmpty(request.Headers.Authorization);

        var isAjaxOrCacheBusted =
            request.Query.ContainsKey("handler") ||
            request.Query.ContainsKey("_t");

        var attemptCache = isCacheableMethod && !isAdminOrAuthenticated && !isAjaxOrCacheBusted;

        context.EnableOutputCaching = attemptCache;
        context.AllowCacheLookup = attemptCache;
        context.AllowCacheStorage = attemptCache;
        context.AllowLocking = true;
        context.ResponseExpirationTimeSpan = _expiration;
        context.CacheVaryByRules.QueryKeys = "*";

        return ValueTask.CompletedTask;
    }

    ValueTask IOutputCachePolicy.ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }

    ValueTask IOutputCachePolicy.ServeResponseAsync(OutputCacheContext context, CancellationToken cancellationToken)
    {
        var response = context.HttpContext.Response;

        var cacheControl = response.Headers.CacheControl.ToString();
        var forbidsStorage =
            cacheControl.Contains("no-store", StringComparison.OrdinalIgnoreCase) ||
            cacheControl.Contains("no-cache", StringComparison.OrdinalIgnoreCase) ||
            cacheControl.Contains("private", StringComparison.OrdinalIgnoreCase);

        if (!StringValues.IsNullOrEmpty(response.Headers.SetCookie) ||
            response.StatusCode != StatusCodes.Status200OK ||
            forbidsStorage)
        {
            context.AllowCacheStorage = false;
        }

        return ValueTask.CompletedTask;
    }
}
