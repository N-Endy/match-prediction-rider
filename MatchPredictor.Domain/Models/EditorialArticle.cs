namespace MatchPredictor.Domain.Models;

public class EditorialArticle
{
    public int Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = "Weekly Data Journal";
    public string ArticleKind { get; set; } = "WeeklyRecap";
    public string Summary { get; set; } = string.Empty;
    public string ContentHtml { get; set; } = string.Empty;
    public string AuthorName { get; set; } = "Nelson Okafor";
    public string AuthorRole { get; set; } = "Founder & Quantitative Developer, MatchPredictor";
    public string ReadingTime { get; set; } = "5 min read";
    public int WordCount { get; set; }
    public string DataSnapshotJson { get; set; } = "{}";
    public bool IsPublished { get; set; } = true;
    public DateTime PublishedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
