namespace MatchPredictor.Domain.Models;

public class ContactMessage
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool IsReviewed { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
