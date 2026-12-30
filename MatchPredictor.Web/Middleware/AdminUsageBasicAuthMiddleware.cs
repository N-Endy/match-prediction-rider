using System.Security.Cryptography;
using System.Text;
using MatchPredictor.Infrastructure.Configuration;
using MatchPredictor.Web.Services;

namespace MatchPredictor.Web.Middleware;

/// <summary>
/// HTTP Basic Auth gate for operator-only surfaces: the usage dashboard,
/// scrape status, ops health, analytics, and admin APIs. Also soft-detects
/// admin presence (Basic Auth header or AdminUi cookie) on public pages so
/// prediction cards can show operator-only controls.
/// </summary>
public class AdminUsageBasicAuthMiddleware
{
    private static readonly string[] ProtectedPathPrefixes =
    [
        "/admin",
        "/analytics",
        "/ScrapeStatus",
        "/ops/health"
    ];

    private readonly RequestDelegate _next;
    private readonly IConfiguration _configuration;
    private readonly IAdminUiTicketService _adminUiTicketService;
    private readonly ILogger<AdminUsageBasicAuthMiddleware> _logger;

    public AdminUsageBasicAuthMiddleware(
        RequestDelegate next,
        IConfiguration configuration,
        IAdminUiTicketService adminUiTicketService,
        ILogger<AdminUsageBasicAuthMiddleware> logger)
    {
        _next = next;
        _configuration = configuration;
        _adminUiTicketService = adminUiTicketService;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var username = _configuration["UsageDashboard:Username"]
                       ?? _configuration["Hangfire:Username"];
        var password = _configuration["UsageDashboard:Password"]
                       ?? _configuration["Hangfire:Password"];

        var hasConfiguredCredentials = !IsPlaceholderOrEmpty(username) &&
                                       !IsPlaceholderOrEmpty(password);

        var authHeader = context.Request.Headers.Authorization.ToString();
        var hasValidBasicAuth = hasConfiguredCredentials &&
                                TryValidateBasicAuth(authHeader, username!, password!);
        var hasValidTicket = _adminUiTicketService.IsAuthenticated(context);

        if (hasValidBasicAuth || hasValidTicket)
        {
            context.Items[AdminOperatorKeys.HttpContextItem] = true;
        }

        // Allow /admin/selections, /admin/operations, /admin/twitterstudio, /admin/sourcecomparison, and /admin/live to pass through to dedicated passkey-gated PrivateSelectionsAuthAttribute
        // which returns HTTP 404 for unauthenticated callers rather than prompting for Basic Auth.
        if (context.Request.Path.StartsWithSegments("/admin/selections", StringComparison.OrdinalIgnoreCase) ||
            context.Request.Path.StartsWithSegments("/admin/operations", StringComparison.OrdinalIgnoreCase) ||
            context.Request.Path.StartsWithSegments("/admin/twitterstudio", StringComparison.OrdinalIgnoreCase) ||
            context.Request.Path.StartsWithSegments("/admin/sourcecomparison", StringComparison.OrdinalIgnoreCase) ||
            context.Request.Path.StartsWithSegments("/admin/live", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        var isProtected = ProtectedPathPrefixes.Any(prefix =>
            context.Request.Path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
            || (_configuration.IsAiTipsterLoginRequired() &&
                context.Request.Path.StartsWithSegments("/aitipster", StringComparison.OrdinalIgnoreCase));
        if (!isProtected)
        {
            await _next(context);
            return;
        }

        if (!hasConfiguredCredentials)
        {
            _logger.LogError("Admin dashboard credentials are not configured. Denying access to {Path}.", context.Request.Path);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsync("Admin dashboard credentials are not configured.");
            return;
        }

        // Allow operators who already authenticated via Basic Auth (and hold the encrypted
        // HttpOnly SameSite=Strict MP_ADMIN_UI cookie) to call /admin/api/score-link/* from
        // public prediction cards where browsers do not attach cached Basic Auth headers.
        var isAdminScoreLinkApi = context.Request.Path.StartsWithSegments("/admin/api/score-link", StringComparison.OrdinalIgnoreCase);
        if (!hasValidBasicAuth && !(isAdminScoreLinkApi && hasValidTicket))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"Admin Dashboard\"";
            return;
        }

        if (hasValidBasicAuth && !hasValidTicket)
        {
            _adminUiTicketService.SignIn(context);
        }

        await _next(context);
    }

    private static bool TryValidateBasicAuth(string authHeader, string expectedUsername, string expectedPassword)
    {
        if (string.IsNullOrWhiteSpace(authHeader) ||
            !authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var encodedCredentials = authHeader["Basic ".Length..].Trim();
            var decodedBytes = Convert.FromBase64String(encodedCredentials);
            var credentials = Encoding.UTF8.GetString(decodedBytes).Split(':', 2);

            return credentials.Length == 2 &&
                   FixedTimeEquals(credentials[0], expectedUsername) &&
                   FixedTimeEquals(credentials[1], expectedPassword);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsPlaceholderOrEmpty(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var trimmed = value.Trim();
        return trimmed.StartsWith("(set via", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("(stored in", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Use env var", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("CHANGE_ME", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool FixedTimeEquals(string provided, string expected)
    {
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }
}
