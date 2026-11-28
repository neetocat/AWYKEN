namespace AWYKEN.Shared.Data;

/// <summary>A teacher access code for one subject on one student profile.</summary>
public sealed class SubjectTeacherAccessRecord
{
    public int Id { get; set; }
    public int ProfileId { get; set; }
    public int ScheduleRecordId { get; set; }
    public required string PasswordHash { get; set; }
}
