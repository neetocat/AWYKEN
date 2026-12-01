using AWYKEN.Shared.Services;

namespace AWYKEN.Shared.Data;

/// <summary>
/// Shared database operations used by all pages, keeping their profile and
/// schedule values in sync with the same Azure SQL Database source of truth.
/// </summary>
/// Encapsulation
public interface IAwykenDataService
{
    bool IsAuthenticated { get; }
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<string?> SignUpAsync(string displayName, string email, string password, bool consentGiven, CancellationToken cancellationToken = default);
    Task<string?> SignInAsync(string email, string password, CancellationToken cancellationToken = default);
    Task<string?> DeleteMyAccountAsync(string currentPassword, CancellationToken cancellationToken = default);
    Task<string?> ChangePasswordAsync(string currentPassword, string newPassword, string confirmation,
        CancellationToken cancellationToken = default); 
    Task<string?> SubmitAccountRemovalRequestAsync(string reason, byte[] idImage, string contentType, CancellationToken cancellationToken = default);
    Task<bool> HasPendingAccountRemovalRequestAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AccountRemovalRequestSummary>> GetAccountRemovalRequestsAsync(CancellationToken cancellationToken = default);
    Task<string?> ReviewAccountRemovalRequestAsync(int requestId, bool approve, CancellationToken cancellationToken = default);
    Task<bool> AccountExistsAsync(string email, CancellationToken cancellationToken = default);
    /// <summary>True when the signed-in account is an administrator (sees <c>/admin</c>).</summary>
    Task<bool> IsAdminAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AdminUserSummary>> GetAdminUsersAsync(CancellationToken cancellationToken = default);
    Task<string?> SetAdminRoleAsync(int profileId, bool isAdmin, CancellationToken cancellationToken = default);
    Task<string?> SetAccountDisabledAsync(int profileId, bool isDisabled, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AdminActivityLogRecord>> GetAdminActivityLogsAsync(int take = 100,
        CancellationToken cancellationToken = default);
    Task<AppSettingsSnapshot> GetAppSettingsAsync(CancellationToken cancellationToken = default);
    Task<string?> UpdateAppSettingsAsync(string appName, bool signupsEnabled, bool maintenanceMode,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AnnouncementRecord>> GetPublishedAnnouncementsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AnnouncementRecord>> GetAnnouncementsAsync(CancellationToken cancellationToken = default);
    Task<string?> SaveAnnouncementAsync(int? id, string title, string body, bool isPublished,
        CancellationToken cancellationToken = default);
    Task<string?> DeleteAnnouncementAsync(int id, CancellationToken cancellationToken = default);
    Task SignOutAsync(DateOnly refreshDate, CancellationToken cancellationToken = default);
    Task RefreshAsync(DateOnly date, CancellationToken cancellationToken = default);
    Task RefreshWeekAsync(DateOnly weekStart, CancellationToken cancellationToken = default);
    Task RefreshMonthAsync(DateOnly monthStart, CancellationToken cancellationToken = default);
    Task SaveScheduleItemAsync(ScheduleItem item, DateOnly date, CancellationToken cancellationToken = default);
    Task SaveImportedScheduleAsync(IEnumerable<ScheduleItem> items, DateOnly referenceDate, CancellationToken cancellationToken = default);
    Task SaveImportedProfileAsync(StudentProfile student, DateOnly referenceDate, CancellationToken cancellationToken = default);
    Task SaveProfileAsync(StudentProfile student, CommuteLocationSettings locations, DateOnly referenceDate,
        CancellationToken cancellationToken = default);
    Task SaveCommuteLocationsAsync(CommuteLocationSettings locations, DateOnly refreshDate, CancellationToken cancellationToken = default);
    Task DeleteScheduleItemAsync(string id, DateOnly date, CancellationToken cancellationToken = default);
    Task SaveCourseNoteAsync(string scheduleId, DateOnly classDate, string text, string? reminder, bool remindMe, string createdAtText,
        string? attendanceStatus, byte[]? imageData, string? imageContentType,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CourseNoteRecord>> GetCourseNotesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AttendanceSummaryRecord>> GetAttendanceSummaryAsync(CancellationToken cancellationToken = default);
    Task<CourseNoteRecord?> GetCourseNoteAsync(string scheduleId, DateOnly classDate,
        CancellationToken cancellationToken = default);
    Task UpdateCourseNoteAsync(int noteId, string text, string? reminder, bool remindMe, string createdAtText,
        string? attendanceStatus, byte[]? imageData, string? imageContentType,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ScheduleItem>> GetAllScheduleItemsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StudentIncentiveRecord>> GetStudentIncentivesAsync(int scheduleRecordId,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<int, int>> GetStudentIncentiveTotalsAsync(CancellationToken cancellationToken = default);
    Task<bool> HasTeacherPinAsync(int scheduleRecordId, CancellationToken cancellationToken = default);
    Task<string?> CreateTeacherPinAsync(int scheduleRecordId, string pin, string confirmation, CancellationToken cancellationToken = default);
    Task<bool> ValidateTeacherPinAsync(int scheduleRecordId, string pin, CancellationToken cancellationToken = default);
    Task AddStudentIncentiveAsync(int scheduleRecordId, string teacherPin, int points, string reason,
        CancellationToken cancellationToken = default);
}
