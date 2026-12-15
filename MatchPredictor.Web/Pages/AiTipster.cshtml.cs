using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Web.Configuration;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.RateLimiting;

namespace MatchPredictor.Web.Pages;

[OutputCache(PolicyName = PublicPageOutputCachePolicy.PolicyName)]
[EnableRateLimiting(RateLimitPolicies.AiTipster)]
public class AiTipsterModel : PageModel
{
    private readonly IOperationsTipsterService _tipsterService;
    private readonly ILogger<AiTipsterModel> _logger;

    public AiTipsterModel(
        IOperationsTipsterService tipsterService,
        ILogger<AiTipsterModel> logger)
    {
        _tipsterService = tipsterService;
        _logger = logger;
    }

    public OperationsDossierDto? Dossier { get; private set; }

    public async Task OnGetAsync(CancellationToken ct = default)
    {
        try
        {
            Dossier = await _tipsterService.GetOperationsDossierAsync(null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug("Public AI Tipster request canceled by client before dossier completed.");
            Dossier = null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load public AI Tipster dossier.");
            Dossier = null;
        }
    }
}
