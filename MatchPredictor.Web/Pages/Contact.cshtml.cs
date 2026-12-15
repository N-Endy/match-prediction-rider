using System.ComponentModel.DataAnnotations;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using MatchPredictor.Web.Services;

namespace MatchPredictor.Web.Pages;

[EnableRateLimiting(RateLimitPolicies.Contact)]
public class ContactModel : PageModel
{
    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<ContactModel> _logger;

    public ContactModel(ApplicationDbContext dbContext, ILogger<ContactModel> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    [BindProperty]
    public ContactInquiryInput Input { get; set; } = new();

    public bool SubmittedSuccessfully { get; private set; }
    public string? StatusMessage { get; private set; }

    public void OnGet()
    {
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        // Silent honeypot check to drop automated form spam without tipping off bots.
        if (!string.IsNullOrWhiteSpace(Input.Website))
        {
            SubmittedSuccessfully = true;
            StatusMessage = "Thank you — your message has been received.";
            return Page();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var safeTopic = string.IsNullOrWhiteSpace(Input.Topic) ? "General Feedback" : Input.Topic.Trim();
        var trimmedName = Input.Name.Trim();
        var trimmedEmail = Input.Email.Trim();
        var trimmedMessage = Input.Message.Trim();

        var record = new ContactMessage
        {
            Name = trimmedName,
            Email = trimmedEmail,
            Topic = safeTopic,
            Message = trimmedMessage,
            IsReviewed = false,
            CreatedAtUtc = DateTime.UtcNow
        };

        _dbContext.ContactMessages.Add(record);
        await _dbContext.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Contact inquiry stored. ContactMessageId={ContactMessageId}, Topic={Topic}, MessageLength={MessageLength}",
            record.Id,
            safeTopic,
            trimmedMessage.Length);

        SubmittedSuccessfully = true;
        StatusMessage = $"Thank you, {trimmedName}. Your {safeTopic.ToLowerInvariant()} inquiry has been recorded. We typically respond within 2 business days.";
        Input = new ContactInquiryInput();
        ModelState.Clear();
        return Page();
    }
}

public sealed class ContactInquiryInput
{
    [Required(ErrorMessage = "Please enter your name.")]
    [StringLength(100, MinimumLength = 2, ErrorMessage = "Name must be between 2 and 100 characters.")]
    public string Name { get; set; } = string.Empty;

    [Required(ErrorMessage = "Please enter a valid email address.")]
    [EmailAddress(ErrorMessage = "Please enter a valid email address.")]
    [StringLength(160)]
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Please select a topic.")]
    [StringLength(64)]
    public string Topic { get; set; } = "Score or Settlement Correction";

    [Required(ErrorMessage = "Please include details in your message.")]
    [StringLength(2000, MinimumLength = 15, ErrorMessage = "Message must be between 15 and 2000 characters.")]
    public string Message { get; set; } = string.Empty;

    /// <summary>Hidden anti-spam honeypot field — legitimate users leave this empty.</summary>
    public string? Website { get; set; }
}
