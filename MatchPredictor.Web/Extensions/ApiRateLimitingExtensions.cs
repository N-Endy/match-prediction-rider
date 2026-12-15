using System.Threading.RateLimiting;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;

namespace MatchPredictor.Web.Extensions;

public static class ApiRateLimitingExtensions
{
    public static IServiceCollection AddMatchPredictorRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, token) =>
            {
                var logger = context.HttpContext.RequestServices
                    .GetRequiredService<ILoggerFactory>()
                    .CreateLogger("RateLimiting");
                var policyName = context.HttpContext.GetEndpoint()?.Metadata
                    .GetMetadata<EnableRateLimitingAttribute>()?.PolicyName ?? "unknown";

                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString("0");
                }

                logger.LogWarning(
                    "Rate limit rejected for policy {PolicyName} on {Path} from {ClientKey}.",
                    policyName,
                    context.HttpContext.Request.Path,
                    BuildClientKey(context.HttpContext));

                if (context.HttpContext.Request.Path.StartsWithSegments("/api"))
                {
                    context.HttpContext.Response.ContentType = "application/json";
                    await context.HttpContext.Response.WriteAsJsonAsync(
                        new { message = "Too many requests. Please slow down and try again shortly." },
                        cancellationToken: token);
                }
            };

            options.AddPolicy(
                RateLimitPolicies.AiChat,
                httpContext => RateLimitPartition.GetSlidingWindowLimiter(
                    BuildClientKey(httpContext),
                    _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = 12,
                        Window = TimeSpan.FromMinutes(1),
                        SegmentsPerWindow = 4,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy(
                RateLimitPolicies.QuickSlip,
                httpContext => RateLimitPartition.GetFixedWindowLimiter(
                    BuildClientKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 6,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy(
                RateLimitPolicies.AiTipster,
                httpContext => RateLimitPartition.GetFixedWindowLimiter(
                    BuildClientKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 20,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy(
                RateLimitPolicies.Contact,
                httpContext => RateLimitPartition.GetFixedWindowLimiter(
                    BuildClientKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 5,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy(
                RateLimitPolicies.Booking,
                httpContext => RateLimitPartition.GetFixedWindowLimiter(
                    BuildClientKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 6,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy(
                RateLimitPolicies.Tracking,
                httpContext => RateLimitPartition.GetTokenBucketLimiter(
                    BuildClientKey(httpContext),
                    _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = 120,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        TokensPerPeriod = 120,
                        ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                        AutoReplenishment = true
                    }));

            options.AddPolicy(
                RateLimitPolicies.ValueBets,
                httpContext => RateLimitPartition.GetFixedWindowLimiter(
                    BuildClientKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
        });

        return services;
    }

    private static string BuildClientKey(HttpContext httpContext)
    {
        // Always partition by the resolved RemoteIpAddress (populated by UseForwardedHeaders
        // with ForwardLimit = 1). Never trust raw client cookies or unvalidated X-Forwarded-For,
        // which allow callers to rotate values per request and bypass rate limits.
        return $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
    }
}
