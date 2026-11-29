namespace AWYKEN.Shared.Data;

public sealed class AccountRemovalRequestRecord
{
    public int Id { get; set; }
    public int ProfileId { get; set; }
    public required string Email { get; set; }
    public required string Reason { get; set; }
    public byte[]? IdImage { get; set; }
    public string? IdImageContentType { get; set; }
    public string Status { get; set; } = "Pending";
    public DateTime RequestedAtUtc { get; set; }
    public DateTime? ReviewedAtUtc { get; set; }
    public int? ReviewedByProfileId { get; set; }
}

public sealed record AccountRemovalRequestSummary(
    int Id, int ProfileId, string Email, string Reason, string IdImageDataUrl,
    string Status, DateTime RequestedAtUtc);
