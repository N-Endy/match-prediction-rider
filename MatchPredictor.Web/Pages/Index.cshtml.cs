using System.Threading.Tasks;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Web.Configuration;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.OutputCaching;

namespace MatchPredictor.Web.Pages;

[OutputCache(PolicyName = PublicPageOutputCachePolicy.PolicyName)]
public class IndexModel : PageModel
{
    public async Task OnGet()
    {
    }
}
