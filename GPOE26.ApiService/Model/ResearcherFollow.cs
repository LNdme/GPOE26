namespace GPOE26.ApiService.Model;

public sealed class ResearcherFollow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public string ResearcherId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Affiliation { get; set; }
    public string? AvatarUrl { get; set; }
    public DateTimeOffset FollowedAt { get; set; } = DateTimeOffset.UtcNow;
}
