using System.Data;
using System.Data.Common;
using System.Globalization;
using AWYKEN.Shared.Configuration;
using AWYKEN.Shared.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AWYKEN.Shared.Data;

/// <summary>
/// Reads and writes the shared Azure SQL Database for all shared pages. Every query is
/// scoped to the signed-in profile (or the anonymous Guest profile) so the cloud rows
/// behave like the previous per-installation local database.
/// </summary>
public sealed class SqlServerAwykenDataService(
    IDbContextFactory<AwykenDbContext> contextFactory,
    DashboardState state,
    LocalAccountSession accountSession,
    AwykenDatabaseSettings settings) : IAwykenDataService
{
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private bool _initialized;

    public bool IsAuthenticated => accountSession.IsAuthenticated;
    public async Task<bool> HasTeacherPinAsync(int scheduleRecordId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        return await db.SubjectTeacherAccess.AsNoTracking()
            .AnyAsync(access => access.ProfileId == profileId && access.ScheduleRecordId == scheduleRecordId,
                cancellationToken);
    }

    public async Task<string?> CreateTeacherPinAsync(int scheduleRecordId, string pin, string confirmation,
        CancellationToken cancellationToken = default)
    {
        if (pin.Length != 4 || !pin.All(char.IsAsciiDigit))
            return "Create a four-digit numeric password.";
        if (!string.Equals(pin, confirmation, StringComparison.Ordinal))
            return "The passwords do not match.";

        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        if (!await db.Schedule.AnyAsync(item => item.Id == scheduleRecordId && item.ProfileId == profileId,
                cancellationToken))
            return "That subject is no longer on this COR.";
        if (await db.SubjectTeacherAccess.AnyAsync(
                access => access.ProfileId == profileId && access.ScheduleRecordId == scheduleRecordId,
                cancellationToken))
            return "A teacher password has already been created for this subject.";

        db.SubjectTeacherAccess.Add(new SubjectTeacherAccessRecord
        {
            ProfileId = profileId,
            ScheduleRecordId = scheduleRecordId,
            PasswordHash = await Task.Run(() => LocalPasswordHasher.Hash(pin), cancellationToken)
        });
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public async Task<bool> ValidateTeacherPinAsync(int scheduleRecordId, string pin, CancellationToken cancellationToken = default)
    {
        if (pin.Length != 4 || !pin.All(char.IsAsciiDigit))
            return false;
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var hash = await db.SubjectTeacherAccess.AsNoTracking()
            .Where(access => access.ProfileId == profileId && access.ScheduleRecordId == scheduleRecordId)
            .Select(access => access.PasswordHash).SingleOrDefaultAsync(cancellationToken);
        return await Task.Run(() => LocalPasswordHasher.Verify(pin, hash), cancellationToken);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
            return;

        await _initializationLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
                return;

            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);

            // Apply schema migrations first. A missing profile gets a null name,
            // which DashboardState presents as Guest; no schedule rows are seeded.
            if (settings.ApplyMigrationsOnStartup)
                await MigrateAsync(db, cancellationToken);

            // Keep an anonymous Guest profile for visitors even after accounts are added.
            if (!await db.Profiles.AnyAsync(profile => profile.Email == null, cancellationToken))
            {
                db.Profiles.Add(new UserProfileRecord { DisplayName = null, Email = null });
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException)
                {
                    // A second client may have inserted the Guest row at the same moment;
                    // that is harmless as long as one anonymous row exists now.
                    db.ChangeTracker.Clear();
                    if (!await db.Profiles.AnyAsync(profile => profile.Email == null, cancellationToken))
                        throw;
                }
            }

            // Optional shared administrator from .env; created once, then it lives in the database.
            await EnsureDefaultAdminAsync(db, cancellationToken);
            await EnsureAppSettingsAsync(db, cancellationToken);

            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    /// <summary>
    /// Creates the shared administrator described by AWYKEN_DEFAULT_ADMIN_EMAIL /
    /// AWYKEN_DEFAULT_ADMIN_PASSWORD when it does not exist yet. Existing roles are controlled
    /// in the database so an administrator demotion is not undone on the next startup.
    /// </summary>
    private async Task EnsureDefaultAdminAsync(AwykenDbContext db, CancellationToken cancellationToken)
    {
        if (!settings.HasDefaultAdmin)
            return;

        var email = settings.DefaultAdminEmail!;
        var existing = await db.Profiles
            .SingleOrDefaultAsync(profile => profile.Email == email, cancellationToken);

        if (existing is not null)
            return;

        var password = settings.DefaultAdminPassword!;
        var hash = await Task.Run(() => LocalPasswordHasher.Hash(password), cancellationToken);
        db.Profiles.Add(new UserProfileRecord
        {
            DisplayName = string.IsNullOrWhiteSpace(settings.DefaultAdminName)
                ? "Administrator"
                : settings.DefaultAdminName.Trim(),
            Email = email,
            IsAdmin = true,
            PasswordHash = hash
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (!await db.Profiles.AnyAsync(profile => profile.Email == email, cancellationToken))
                throw;
        }
    }

    private static async Task EnsureAppSettingsAsync(AwykenDbContext db, CancellationToken cancellationToken)
    {
        if (await db.AppSettings.AnyAsync(item => item.Id == 1, cancellationToken))
            return;

        db.AppSettings.Add(new AppSettingsRecord
        {
            Id = 1,
            AppName = "AWYKEN",
            SignupsEnabled = true,
            MaintenanceMode = false,
            UpdatedAtUtc = DateTime.UtcNow
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (!await db.AppSettings.AnyAsync(item => item.Id == 1, cancellationToken))
                throw;
        }
    }

    /// <summary>
    /// Applies pending migrations through EF Core and turns transport failures into a
    /// message that names the server, the database, and the usual Azure causes.
    /// </summary>
    private async Task MigrateAsync(AwykenDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.Database.MigrateAsync(cancellationToken);
        }
        catch (RetryLimitExceededException exception)
        {
            // The execution strategy already retried; report the newest underlying failure.
            var cause = exception.InnerException ?? exception;
            throw new InvalidOperationException(BuildUnreachableMessage(cause), cause);
        }
        catch (DbException exception)
        {
            throw new InvalidOperationException(BuildUnreachableMessage(exception), exception);
        }
    }

    private string BuildUnreachableMessage(Exception cause) =>
        $"AWYKEN could not reach the Azure SQL database '{settings.InitialCatalog}' on " +
        $"'{settings.DataSource}'. Check the AZURE_SQL_* values in .env (or the environment), " +
        "the Azure SQL firewall rule for this network, and that the database still exists. " +
        $"Underlying error: {cause.Message}";

    public async Task<string?> SignUpAsync(
        string displayName, string email, string password, bool consentGiven,
        CancellationToken cancellationToken = default)
    {
        if (!consentGiven)
            return "Agree to the Data Privacy Act notice before creating an account.";

        await InitializeAsync(cancellationToken);
        var normalizedEmail = NormalizeEmail(email);
        if (!IsValidEmail(normalizedEmail))
            return "Enter a valid email address.";
        if (normalizedEmail.Length > 200)
            return "Email addresses must be 200 characters or fewer.";
        if (password.Length < 8)
            return "Use a password with at least 8 characters.";

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var appSettings = await db.AppSettings.AsNoTracking()
            .SingleAsync(item => item.Id == 1, cancellationToken);
        if (!appSettings.SignupsEnabled)
            return "New account sign-ups are currently disabled.";

        if (await db.Profiles.AnyAsync(profile => profile.Email == normalizedEmail, cancellationToken))
            return "An account with that email already exists. Log in instead.";

        var profile = new UserProfileRecord
        {
            DisplayName = string.IsNullOrWhiteSpace(displayName)
                ? normalizedEmail[..normalizedEmail.IndexOf('@')]
                : displayName.Trim(),
            Email = normalizedEmail,
            // Public sign-up cannot grant administrator access based on an unverified email.
            // An existing administrator promotes accounts through the protected admin panel.
            IsAdmin = false,
            PasswordHash = await Task.Run(() => LocalPasswordHasher.Hash(password), cancellationToken),
            AccountStatus = "Active",
            ConsentGivenAtUtc = DateTime.UtcNow,
            RegisteredAt = DateTime.UtcNow,
            LastActivityAt = DateTime.UtcNow
        };

        try
        {
            db.Profiles.Add(profile);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The unique index on Email catches a sign-up that raced another device.
            return "An account with that email already exists. Log in instead.";
        }

        accountSession.SignIn(profile.Id);
        await RefreshAsync(DateOnly.FromDateTime(DateTime.Today), cancellationToken);
        return null;
    }

    public async Task<string?> SignInAsync(
        string email, string password, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        var normalizedEmail = NormalizeEmail(email);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profile = await db.Profiles
            .SingleOrDefaultAsync(item => item.Email == normalizedEmail, cancellationToken);
        if (profile is null || !await Task.Run(() => LocalPasswordHasher.Verify(password, profile.PasswordHash), cancellationToken))
            return "Email or password is incorrect.";

        if (profile.IsDisabled)
            return "This account is disabled. Contact an administrator.";

        if (profile.IsAdmin)
        {
            db.AdminActivityLogs.Add(new AdminActivityLogRecord
            {
                ActorProfileId = profile.Id,
                ActorEmail = profile.Email!,
                Action = "Administrator sign-in",
                OccurredAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        if (!string.Equals(profile.AccountStatus, "Active", StringComparison.OrdinalIgnoreCase))
            return profile.AccountStatus.Equals("Suspended", StringComparison.OrdinalIgnoreCase)
                ? "This account is suspended. Contact your school administrator."
                : "This account is deactivated. Contact your school administrator.";

        profile.LastActivityAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        accountSession.SignIn(profile.Id);
        await RefreshAsync(DateOnly.FromDateTime(DateTime.Today), cancellationToken);
        return null;
    }

    public async Task<string?> ChangePasswordAsync(string currentPassword, string newPassword,
        string confirmation, CancellationToken cancellationToken = default)
    {
        if (!IsAuthenticated)
            return "Sign in to change your password.";
        if (string.IsNullOrEmpty(currentPassword))
            return "Enter your current password.";
        if (newPassword.Length < 8)
            return "Use a password with at least 8 characters.";
        if (!string.Equals(newPassword, confirmation, StringComparison.Ordinal))
            return "The new passwords do not match.";
        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
            return "Choose a password different from your current one.";

        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var profile = await db.Profiles.SingleOrDefaultAsync(item => item.Id == profileId && item.Email != null,
            cancellationToken);
        if (profile?.PasswordHash is null || !await Task.Run(
                () => LocalPasswordHasher.Verify(currentPassword, profile.PasswordHash), cancellationToken))
            return "Your current password is incorrect.";

        profile.PasswordHash = await Task.Run(() => LocalPasswordHasher.Hash(newPassword), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public async Task<string?> DeleteMyAccountAsync(string currentPassword, CancellationToken cancellationToken = default)
    {
        if (!IsAuthenticated)
            return "Sign in to delete your account.";
        if (string.IsNullOrWhiteSpace(currentPassword))
            return "Enter your password to confirm account deletion.";

        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var profile = await db.Profiles.SingleOrDefaultAsync(item => item.Id == profileId && item.Email != null, cancellationToken);
        if (profile?.PasswordHash is null || !await Task.Run(() => LocalPasswordHasher.Verify(currentPassword, profile.PasswordHash), cancellationToken))
            return "Your password is incorrect.";

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Courses.Where(item => item.ProfileId == profileId).ExecuteDeleteAsync(cancellationToken);
            await db.StudentIncentives.Where(item => item.ProfileId == profileId).ExecuteDeleteAsync(cancellationToken);
            await db.SubjectTeacherAccess.Where(item => item.ProfileId == profileId).ExecuteDeleteAsync(cancellationToken);
            await db.Schedule.Where(item => item.ProfileId == profileId).ExecuteDeleteAsync(cancellationToken);
            await db.AccountRemovalRequests.Where(item => item.ProfileId == profileId).ExecuteDeleteAsync(cancellationToken);
            await db.Profiles.Where(item => item.Id == profileId).ExecuteDeleteAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });

        accountSession.SignOut();
        await RefreshAsync(DateOnly.FromDateTime(DateTime.Today), cancellationToken);
        return null;
    }

    public async Task<string?> SubmitAccountRemovalRequestAsync(string reason, byte[] idImage, string contentType,
        CancellationToken cancellationToken = default)
    {
        if (!IsAuthenticated) return "Sign in to request account removal.";
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 1000)
            return "Enter a reason of 1,000 characters or fewer.";
        if (idImage is null || idImage.Length == 0 || idImage.Length > 2 * 1024 * 1024 || !IsSupportedIdImage(idImage, contentType))
            return "Attach a valid JPEG, PNG, or WebP image no larger than 2 MB.";

        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var profile = await db.Profiles.SingleOrDefaultAsync(item => item.Id == profileId && item.Email != null, cancellationToken);
        if (profile?.Email is null) return "A signed-in account with an email is required.";
        if (await db.AccountRemovalRequests.AnyAsync(item => item.ProfileId == profileId && item.Status == "Pending", cancellationToken))
            return "You already have a pending account removal request.";

        db.AccountRemovalRequests.Add(new AccountRemovalRequestRecord
        {
            ProfileId = profileId,
            Email = profile.Email,
            Reason = reason.Trim(),
            IdImage = idImage,
            IdImageContentType = contentType,
            Status = "Pending",
            RequestedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public async Task<bool> HasPendingAccountRemovalRequestAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAuthenticated) return false;
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        return await db.AccountRemovalRequests.AnyAsync(item => item.ProfileId == profileId && item.Status == "Pending", cancellationToken);
    }

    public async Task<IReadOnlyList<AccountRemovalRequestSummary>> GetAccountRemovalRequestsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await RequireAdminAsync(db, cancellationToken);
        var pending = await db.AccountRemovalRequests.AsNoTracking()
            .Where(item => item.Status == "Pending")
            .OrderBy(item => item.RequestedAtUtc)
            .ToListAsync(cancellationToken);
        return pending.Select(item => new AccountRemovalRequestSummary(item.Id, item.ProfileId, item.Email, item.Reason,
            item.IdImage is null ? "" : $"data:{item.IdImageContentType};base64,{Convert.ToBase64String(item.IdImage)}",
            item.Status, item.RequestedAtUtc)).ToList();
    }

    public async Task<string?> ReviewAccountRemovalRequestAsync(int requestId, bool approve, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var admin = await RequireAdminAsync(db, cancellationToken);
        var request = await db.AccountRemovalRequests.SingleOrDefaultAsync(item => item.Id == requestId && item.Status == "Pending", cancellationToken);
        if (request is null) return "That request is no longer pending.";
        if (admin.Id == request.ProfileId) return "You cannot review your own removal request.";

        var targetEmail = request.Email;
        var targetProfileId = request.ProfileId;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            request.Status = approve ? "Approved" : "Rejected";
            request.ReviewedAtUtc = DateTime.UtcNow;
            request.ReviewedByProfileId = admin.Id;
            request.IdImage = null;
            request.IdImageContentType = null;
            db.AdminActivityLogs.Add(new AdminActivityLogRecord
            {
                ActorProfileId = admin.Id, ActorEmail = admin.Email!,
                Action = approve ? "Account removal approved" : "Account removal rejected",
                TargetProfileId = targetProfileId, TargetEmail = targetEmail, OccurredAtUtc = DateTime.UtcNow
            });
            if (approve)
            {
                await db.Courses.Where(item => item.ProfileId == targetProfileId).ExecuteDeleteAsync(cancellationToken);
                await db.StudentIncentives.Where(item => item.ProfileId == targetProfileId).ExecuteDeleteAsync(cancellationToken);
                await db.SubjectTeacherAccess.Where(item => item.ProfileId == targetProfileId).ExecuteDeleteAsync(cancellationToken);
                await db.AccountRemovalRequests.Where(item => item.ProfileId == targetProfileId && item.Id != requestId)
                    .ExecuteDeleteAsync(cancellationToken);
                await db.Schedule.Where(item => item.ProfileId == targetProfileId).ExecuteDeleteAsync(cancellationToken);
                await db.Profiles.Where(item => item.Id == targetProfileId).ExecuteDeleteAsync(cancellationToken);
            }
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });
        return null;
    }

    private static bool IsSupportedIdImage(byte[] image, string contentType) => contentType switch
    {
        "image/jpeg" => image.Length >= 3 && image[0] == 0xFF && image[1] == 0xD8 && image[2] == 0xFF,
        "image/png" => image.Length >= 8 && image.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "image/webp" => image.Length >= 12 && System.Text.Encoding.ASCII.GetString(image, 0, 4) == "RIFF" && System.Text.Encoding.ASCII.GetString(image, 8, 4) == "WEBP",
        _ => false
    };

    public async Task<bool> IsAdminAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        if (accountSession.ProfileId is not int profileId)
            return false;

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Profiles.AsNoTracking()
            .Where(profile => profile.Id == profileId)
            .Select(profile => profile.IsAdmin && !profile.IsDisabled)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AdminUserSummary>> GetAdminUsersAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await RequireAdminAsync(db, cancellationToken);
        return await db.Profiles.AsNoTracking()
            .Where(profile => profile.Email != null)
            .OrderBy(profile => profile.Email)
            .Select(profile => new AdminUserSummary(
                profile.Id, profile.DisplayName, profile.Email!, profile.IsAdmin, profile.IsDisabled))
            .ToListAsync(cancellationToken);
    }

    public async Task<string?> SetAdminRoleAsync(int profileId, bool isAdmin,
        CancellationToken cancellationToken = default)
    {
        if (profileId <= 0)
            return "Select a valid account.";

        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken);
            var actor = await RequireAdminAsync(db, cancellationToken);
            var target = await db.Profiles.SingleOrDefaultAsync(
                profile => profile.Id == profileId && profile.Email != null, cancellationToken);
            if (target is null)
                return "That account could not be found.";
            if (target.IsDisabled && isAdmin)
                return "Enable the account before granting administrator access.";
            if (target.Id == actor.Id && !isAdmin)
                return "You cannot remove your own administrator access.";
            if (target.IsAdmin == isAdmin)
                return null;

            if (!isAdmin && target.IsAdmin && !target.IsDisabled && await db.Profiles.CountAsync(
                    profile => profile.IsAdmin && !profile.IsDisabled && profile.Email != null,
                    cancellationToken) <= 1)
                return "The last enabled administrator cannot be demoted.";

            target.IsAdmin = isAdmin;
            db.AdminActivityLogs.Add(new AdminActivityLogRecord
            {
                ActorProfileId = actor.Id,
                ActorEmail = actor.Email!,
                Action = isAdmin ? "Administrator promoted" : "Administrator demoted",
                TargetProfileId = target.Id,
                TargetEmail = target.Email,
                OccurredAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return null;
        });
    }

    public async Task<string?> SetAccountDisabledAsync(int profileId, bool isDisabled,
        CancellationToken cancellationToken = default)
    {
        if (profileId <= 0)
            return "Select a valid account.";

        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken);
            var actor = await RequireAdminAsync(db, cancellationToken);
            var target = await db.Profiles.SingleOrDefaultAsync(
                profile => profile.Id == profileId && profile.Email != null, cancellationToken);
            if (target is null)
                return "That account could not be found.";
            if (target.Id == actor.Id && isDisabled)
                return "You cannot disable your own account.";
            if (target.IsDisabled == isDisabled)
                return null;

            if (isDisabled && target.IsAdmin && await db.Profiles.CountAsync(
                    profile => profile.IsAdmin && !profile.IsDisabled && profile.Email != null,
                    cancellationToken) <= 1)
                return "The last enabled administrator cannot be disabled.";

            target.IsDisabled = isDisabled;
            db.AdminActivityLogs.Add(new AdminActivityLogRecord
            {
                ActorProfileId = actor.Id,
                ActorEmail = actor.Email!,
                Action = isDisabled ? "Account disabled" : "Account enabled",
                TargetProfileId = target.Id,
                TargetEmail = target.Email,
                OccurredAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return null;
        });
    }

    public async Task<IReadOnlyList<AdminActivityLogRecord>> GetAdminActivityLogsAsync(
        int take = 100, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await RequireAdminAsync(db, cancellationToken);
        take = Math.Clamp(take, 1, 250);
        return await db.AdminActivityLogs.AsNoTracking()
            .OrderByDescending(item => item.OccurredAtUtc)
            .ThenByDescending(item => item.Id)
            .Take(take)
            .ToListAsync(cancellationToken);
    }

    public async Task<AppSettingsSnapshot> GetAppSettingsAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var appSettings = await db.AppSettings.AsNoTracking()
            .SingleAsync(item => item.Id == 1, cancellationToken);
        return new AppSettingsSnapshot(
            appSettings.AppName, appSettings.SignupsEnabled,
            appSettings.MaintenanceMode, appSettings.UpdatedAtUtc);
    }

    public async Task<string?> UpdateAppSettingsAsync(string appName, bool signupsEnabled,
        bool maintenanceMode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(appName) || appName.Trim().Length > 100)
            return "The app name must be between 1 and 100 characters.";

        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var actor = await RequireAdminAsync(db, cancellationToken);
        var appSettings = await db.AppSettings.SingleAsync(item => item.Id == 1, cancellationToken);
        appSettings.AppName = appName.Trim();
        appSettings.SignupsEnabled = signupsEnabled;
        appSettings.MaintenanceMode = maintenanceMode;
        appSettings.UpdatedAtUtc = DateTime.UtcNow;
        appSettings.UpdatedByEmail = actor.Email;
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public async Task<IReadOnlyList<AnnouncementRecord>> GetPublishedAnnouncementsAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Announcements.AsNoTracking()
            .Where(item => item.IsPublished)
            .OrderByDescending(item => item.PublishedAtUtc)
            .ThenByDescending(item => item.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AnnouncementRecord>> GetAnnouncementsAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await RequireAdminAsync(db, cancellationToken);
        return await db.Announcements.AsNoTracking()
            .OrderByDescending(item => item.UpdatedAtUtc)
            .ThenByDescending(item => item.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<string?> SaveAnnouncementAsync(int? id, string title, string body,
        bool isPublished, CancellationToken cancellationToken = default)
    {
        title = title.Trim();
        body = body.Trim();
        if (title.Length is < 1 or > 160)
            return "Add a title between 1 and 160 characters.";
        if (body.Length is < 1 or > 10000)
            return "Add a message between 1 and 10,000 characters.";

        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var actor = await RequireAdminAsync(db, cancellationToken);
        var now = DateTime.UtcNow;
        AnnouncementRecord announcement;
        if (id is int announcementId)
        {
            announcement = await db.Announcements.SingleOrDefaultAsync(
                item => item.Id == announcementId, cancellationToken)
                ?? throw new InvalidOperationException("That announcement could not be found.");
        }
        else
        {
            announcement = new AnnouncementRecord { CreatedAtUtc = now };
            db.Announcements.Add(announcement);
        }

        var wasPublished = announcement.IsPublished;
        announcement.Title = title;
        announcement.Body = body;
        announcement.IsPublished = isPublished;
        announcement.UpdatedAtUtc = now;
        if (isPublished && !wasPublished)
            announcement.PublishedAtUtc = now;

        db.AdminActivityLogs.Add(new AdminActivityLogRecord
        {
            ActorProfileId = actor.Id,
            ActorEmail = actor.Email!,
            Action = isPublished ? "Announcement published or updated" : "Announcement saved as draft",
            OccurredAtUtc = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public async Task<string?> DeleteAnnouncementAsync(int id,
        CancellationToken cancellationToken = default)
    {
        if (id <= 0)
            return "Select a valid announcement.";

        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var actor = await RequireAdminAsync(db, cancellationToken);
        var announcement = await db.Announcements.SingleOrDefaultAsync(
            item => item.Id == id, cancellationToken);
        if (announcement is null)
            return "That announcement could not be found.";

        db.Announcements.Remove(announcement);
        db.AdminActivityLogs.Add(new AdminActivityLogRecord
        {
            ActorProfileId = actor.Id,
            ActorEmail = actor.Email!,
            Action = "Announcement deleted",
            OccurredAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private async Task<UserProfileRecord> RequireAdminAsync(
        AwykenDbContext db, CancellationToken cancellationToken)
    {
        if (accountSession.ProfileId is not int profileId)
            throw new UnauthorizedAccessException("Administrator access is required.");

        var actor = await db.Profiles.SingleOrDefaultAsync(
            profile => profile.Id == profileId, cancellationToken);
        if (actor is null || actor.IsDisabled || !actor.IsAdmin || actor.Email is null)
            throw new UnauthorizedAccessException("Administrator access is required.");
        return actor;
    }

    private static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    public async Task SignOutAsync(DateOnly refreshDate, CancellationToken cancellationToken = default)
    {
        accountSession.SignOut();
        await RefreshAsync(refreshDate, cancellationToken);
    }

    public async Task<bool> AccountExistsAsync(string email, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        var normalizedEmail = NormalizeEmail(email);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Profiles.AsNoTracking()
            .AnyAsync(profile => profile.Email == normalizedEmail, cancellationToken);
    }

    private static bool IsValidEmail(string email)
    {
        try
        {
            return new System.Net.Mail.MailAddress(email).Address.Equals(email, StringComparison.OrdinalIgnoreCase);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private async Task<int> GetCurrentProfileIdAsync(AwykenDbContext db, CancellationToken cancellationToken)
    {
        if (accountSession.ProfileId is int signedInProfileId)
        {
            var isEnabled = await db.Profiles.AsNoTracking()
                .Where(profile => profile.Id == signedInProfileId)
                .Select(profile => !profile.IsDisabled)
                .SingleOrDefaultAsync(cancellationToken);
            if (!isEnabled)
            {
                accountSession.SignOut();
                throw new UnauthorizedAccessException("This account is disabled or no longer exists.");
            }
            return signedInProfileId;
        }

        // The lowest id keeps the Guest row stable even if an old database holds more than one.
        return await db.Profiles.Where(profile => profile.Email == null)
            .OrderBy(profile => profile.Id)
            .Select(profile => profile.Id)
            .FirstAsync(cancellationToken);
    }

    public async Task RefreshAsync(DateOnly date, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var profile = await db.Profiles.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == profileId, cancellationToken);
        if (profile?.Email is not null && string.Equals(profile.AccountStatus, "Active", StringComparison.OrdinalIgnoreCase))
        {
            var activityAt = DateTime.UtcNow;
            await db.Profiles.Where(item => item.Id == profileId).ExecuteUpdateAsync(update => update.SetProperty(item => item.LastActivityAt, activityAt), cancellationToken);
        }

        var startOfDay = date.ToDateTime(TimeOnly.MinValue);
        var startOfNextDay = date.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var allRows = await db.Schedule
            .Where(item => item.ProfileId == profileId)
            .ToListAsync(cancellationToken);
        await ApplyAcademicCatalogAsync(db, profileId, profile, allRows, cancellationToken);
        var day = date.DayOfWeek.ToString()[..3];
        var rows = allRows
            .Where(item => item.Days is null
                ? item.StartsAt >= startOfDay && item.StartsAt < startOfNextDay
                : item.Days.Contains($"|{day}|", StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.StartsAt)
            .ToList();

        ApplyToSharedState(profile, rows);
        await ApplyReminderAlertsAsync(db, profileId, cancellationToken);
    }

    public async Task RefreshWeekAsync(DateOnly weekStart, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var profile = await db.Profiles.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == profileId, cancellationToken);
        if (profile?.Email is not null && string.Equals(profile.AccountStatus, "Active", StringComparison.OrdinalIgnoreCase))
        {
            var activityAt = DateTime.UtcNow;
            await db.Profiles.Where(item => item.Id == profileId).ExecuteUpdateAsync(update => update.SetProperty(item => item.LastActivityAt, activityAt), cancellationToken);
        }

        var weekStartDateTime = weekStart.ToDateTime(TimeOnly.MinValue);
        var weekEnd = weekStart.AddDays(7).ToDateTime(TimeOnly.MinValue);
        var weekDays = Enumerable.Range(0, 7)
            .Select(offset => weekStart.AddDays(offset).DayOfWeek.ToString()[..3])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allRows = await db.Schedule
            .Where(item => item.ProfileId == profileId)
            .ToListAsync(cancellationToken);
        await ApplyAcademicCatalogAsync(db, profileId, profile, allRows, cancellationToken);
        var rows = allRows
            .Where(item => item.Days is null
                ? item.StartsAt >= weekStartDateTime && item.StartsAt < weekEnd
                : weekDays.Any(day => item.Days.Contains($"|{day}|", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(item => item.StartsAt)
            .ToList();

        ApplyToSharedState(profile, rows);
        await ApplyReminderAlertsAsync(db, profileId, cancellationToken);
    }

    public async Task RefreshMonthAsync(DateOnly monthStart, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var profile = await db.Profiles.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == profileId, cancellationToken);
        if (profile?.Email is not null && string.Equals(profile.AccountStatus, "Active", StringComparison.OrdinalIgnoreCase))
        {
            var activityAt = DateTime.UtcNow;
            await db.Profiles.Where(item => item.Id == profileId).ExecuteUpdateAsync(update => update.SetProperty(item => item.LastActivityAt, activityAt), cancellationToken);
        }

        var start = monthStart.ToDateTime(TimeOnly.MinValue);
        var end = monthStart.AddMonths(1).ToDateTime(TimeOnly.MinValue);
        var allRows = await db.Schedule
            .Where(item => item.ProfileId == profileId)
            .ToListAsync(cancellationToken);
        await ApplyAcademicCatalogAsync(db, profileId, profile, allRows, cancellationToken);
        // Load all recurring rows plus one-time rows falling inside this month.
        var rows = allRows
            .Where(item => item.Days is not null || (item.StartsAt >= start && item.StartsAt < end))
            .OrderBy(item => item.StartsAt)
            .ToList();

        ApplyToSharedState(profile, rows);
        await ApplyReminderAlertsAsync(db, profileId, cancellationToken);
    }

    private static async Task ApplyAcademicCatalogAsync(
        AwykenDbContext db, int profileId, UserProfileRecord? profile,
        List<ScheduleRecord> rows, CancellationToken cancellationToken)
    {
        var linkedIds = rows
            .Where(row => row.ClassOfferingId is not null)
            .Select(row => row.ClassOfferingId!.Value)
            .Distinct()
            .ToList();
        var catalogRows = linkedIds.Count == 0
            ? new Dictionary<int, AcademicCatalogScheduleData>()
            : await (
                from offering in db.ClassOfferings.AsNoTracking()
                join subject in db.Subjects.AsNoTracking() on offering.SubjectId equals subject.Id
                where linkedIds.Contains(offering.Id)
                    && offering.Status == ClassOfferingStatuses.Published
                    && !offering.IsArchived
                    && !subject.IsArchived
                select new AcademicCatalogScheduleData(
                    offering.Id,
                    offering.SectionCode,
                    offering.Instructor,
                    offering.Room,
                    offering.Days,
                    offering.StartTime,
                    offering.EndTime,
                    offering.TermId,
                    offering.Status,
                    subject.Code,
                    subject.Title,
                    subject.Units))
            .ToDictionaryAsync(item => item.Id, cancellationToken);

        var changed = false;
        foreach (var row in rows)
        {
            if (row.ClassOfferingId is not int offeringId
                || !catalogRows.TryGetValue(offeringId, out var catalog))
                continue;

            changed |= CopyPublishedCatalogToStudentRow(row, catalog);
        }

        var sections = rows.Select(row => row.Section)
            .Append(profile?.Section)
            .Where(section => !string.IsNullOrWhiteSpace(section))
            .Select(NormalizeAcademicKey)
            .Where(section => section.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (sections.Count == 0)
        {
            if (changed)
                await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var terms = await db.AcademicTerms.AsNoTracking()
            .Where(term => !term.IsArchived)
            .Select(term => new { term.Id, term.SchoolYear, term.Semester, term.IsCurrent })
            .ToListAsync(cancellationToken);
        var assignedTerm = NormalizeAcademicKey(profile?.AcademicTerm);
        var term = terms
            .Where(item => assignedTerm.Length > 0
                && assignedTerm.Contains(NormalizeAcademicKey(item.SchoolYear), StringComparison.Ordinal)
                && assignedTerm.Contains(NormalizeAcademicKey(item.Semester), StringComparison.Ordinal))
            .OrderByDescending(item => item.IsCurrent)
            .FirstOrDefault()
            ?? terms.FirstOrDefault(item => item.IsCurrent)
            ?? terms.FirstOrDefault(item => rows.Any(row => row.TermId == item.Id))
            ?? terms.OrderByDescending(item => item.SchoolYear)
                .ThenByDescending(item => item.Semester)
                .FirstOrDefault();
        if (term is null)
        {
            if (changed)
                await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var publishedClasses = await (
                from offering in db.ClassOfferings.AsNoTracking()
                join subject in db.Subjects.AsNoTracking() on offering.SubjectId equals subject.Id
                where offering.TermId == term.Id
                    && offering.Status == ClassOfferingStatuses.Published
                    && !offering.IsArchived
                    && !subject.IsArchived
                select new
                {
                    offering.Id,
                    offering.TermId,
                    offering.SectionCode,
                    offering.Instructor,
                    offering.Room,
                    offering.Days,
                    offering.StartTime,
                    offering.EndTime,
                    subject.Code,
                    subject.Title,
                    subject.Units
                })
            .ToListAsync(cancellationToken);
        publishedClasses = publishedClasses
            .Where(item => sections.Contains(NormalizeAcademicKey(item.SectionCode)))
            .ToList();

        var existingOfferingIds = rows
            .Where(row => row.ClassOfferingId is not null)
            .Select(row => row.ClassOfferingId!.Value)
            .ToHashSet();
        var today = DateTime.Today;
        foreach (var catalog in publishedClasses.Where(item => !existingOfferingIds.Contains(item.Id)))
        {
            var row = new ScheduleRecord
            {
                ProfileId = profileId,
                CourseCode = catalog.Code,
                Title = catalog.Title,
                Section = catalog.SectionCode,
                Instructor = catalog.Instructor,
                Location = catalog.Room,
                Days = catalog.Days,
                MeetingTimes = $"{DateTime.Today.Add(catalog.StartTime.ToTimeSpan()):h:mm tt} – {DateTime.Today.Add(catalog.EndTime.ToTimeSpan()):h:mm tt}",
                StartsAt = today + catalog.StartTime.ToTimeSpan(),
                EndsAt = today + catalog.EndTime.ToTimeSpan(),
                Units = catalog.Units,
                TermId = catalog.TermId,
                ClassOfferingId = catalog.Id,
                Mode = "In person",
                ColorCode = ScheduleColorPalette.ForRecordId(catalog.Id),
                UpdatedAt = DateTime.UtcNow
            };
            db.Schedule.Add(row);
            rows.Add(row);
            changed = true;
        }

        if (changed)
            await db.SaveChangesAsync(cancellationToken);
    }

    private static bool CopyPublishedCatalogToStudentRow(
        ScheduleRecord row, AcademicCatalogScheduleData catalog)
    {
        var meetingTimes = $"{DateTime.Today.Add(catalog.StartTime.ToTimeSpan()):h:mm tt} – {DateTime.Today.Add(catalog.EndTime.ToTimeSpan()):h:mm tt}";
        var startsAt = row.StartsAt.Date + catalog.StartTime.ToTimeSpan();
        var endsAt = row.EndsAt.Date + catalog.EndTime.ToTimeSpan();
        var changed = row.CourseCode != catalog.Code
            || row.Title != catalog.Title
            || row.Section != catalog.SectionCode
            || row.Instructor != catalog.Instructor
            || row.Location != catalog.Room
            || row.Days != catalog.Days
            || row.MeetingTimes != meetingTimes
            || row.Units != catalog.Units
            || row.TermId != catalog.TermId
            || row.StartsAt != startsAt
            || row.EndsAt != endsAt;
        if (!changed)
            return false;

        row.CourseCode = catalog.Code;
        row.Title = catalog.Title;
        row.Section = catalog.SectionCode;
        row.Instructor = catalog.Instructor;
        row.Location = catalog.Room;
        row.Days = catalog.Days;
        row.MeetingTimes = meetingTimes;
        row.Units = catalog.Units;
        row.TermId = catalog.TermId;
        row.StartsAt = startsAt;
        row.EndsAt = endsAt;
        row.UpdatedAt = DateTime.UtcNow;
        return true;
    }

    private static string NormalizeAcademicKey(string? value) => string.IsNullOrWhiteSpace(value)
        ? ""
        : new string(value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private void ApplyToSharedState(UserProfileRecord? profile, IEnumerable<ScheduleRecord> rows)
    {
        // Pages share this state, so every refresh keeps profile, classes, and alerts in sync.
        var student = profile is null
            ? StudentProfile.Empty
            : new StudentProfile(profile.FullName, profile.DisplayName, profile.StudentEmail,
                profile.StudentNumber, profile.College, profile.Program, profile.YearLevel,
                profile.Section, profile.AcademicTerm, profile.StudentAddress, profile.Guardian,
                profile.Gender, profile.DateOfBirth, profile.Phone);
        var commute = profile is null
            ? CommuteLocationSettings.Empty
            : new CommuteLocationSettings(profile.HomeAddress, profile.HomeLatitude, profile.HomeLongitude,
                profile.SchoolAddress, profile.SchoolLatitude, profile.SchoolLongitude,
                profile.LeaveReminderEnabled);
        state.ReplaceFromDatabase(profile?.DisplayName, profile?.Email, rows.Select(ToScheduleItem), student, commute);
    }

    private async Task ApplyReminderAlertsAsync(
        AwykenDbContext db, int profileId, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var start = today.ToDateTime(TimeOnly.MinValue);
        var end = today.AddDays(2).ToDateTime(TimeOnly.MinValue);
        var reminders = await db.Courses.AsNoTracking()
            .Where(note => note.ProfileId == profileId && note.RemindMe
                && note.Reminder != null && note.Reminder != ""
                && note.ClassDate >= start && note.ClassDate < end)
            .OrderBy(note => note.ClassDate)
            .ThenBy(note => note.ClassTimeText)
            .Select(note => new
            {
                note.Id,
                note.ClassDate,
                note.CourseCode,
                note.CourseTitle,
                note.ClassTimeText,
                note.Reminder
            })
            .ToListAsync(cancellationToken);

        state.AppendNotifications(reminders.Select(note =>
        {
            var classDate = DateOnly.FromDateTime(note.ClassDate);
            var isToday = classDate == today;
            return new AppNotification(
                $"reminder-{note.Id}-{today:yyyyMMdd}",
                "Today",
                $"{note.CourseCode} reminder",
                $"{(isToday ? "Today" : "Tomorrow")}: {note.Reminder}",
                $"{(isToday ? "Today" : "Tomorrow")} · {note.ClassTimeText}",
                "reminder",
                true,
                null);
        }));
    }

    private sealed record AcademicCatalogScheduleData(
        int Id, string SectionCode, string Instructor, string Room, string Days,
        TimeOnly StartTime, TimeOnly EndTime, int TermId, string Status,
        string Code, string Title, decimal Units);

    public async Task SaveCommuteLocationsAsync(
        CommuteLocationSettings locations, DateOnly refreshDate, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var profile = await db.Profiles.SingleAsync(item => item.Id == profileId, cancellationToken);
        var endpointsChanged = profile.HomeAddress != locations.HomeAddress
            || profile.HomeLatitude != locations.HomeLatitude
            || profile.HomeLongitude != locations.HomeLongitude
            || profile.SchoolAddress != locations.SchoolAddress
            || profile.SchoolLatitude != locations.SchoolLatitude
            || profile.SchoolLongitude != locations.SchoolLongitude;

        profile.HomeAddress = locations.HomeAddress;
        profile.HomeLatitude = locations.HomeLatitude;
        profile.HomeLongitude = locations.HomeLongitude;
        profile.SchoolAddress = locations.SchoolAddress;
        profile.SchoolLatitude = locations.SchoolLatitude;
        profile.SchoolLongitude = locations.SchoolLongitude;
        profile.LeaveReminderEnabled = locations.LeaveReminderEnabled;

        await db.SaveChangesAsync(cancellationToken);
        if (endpointsChanged)
            state.SetEstimatedTravelMinutes(null);
        await RefreshAsync(refreshDate, cancellationToken);
    }

    public async Task SaveImportedProfileAsync(
        StudentProfile student, DateOnly referenceDate, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var profile = await db.Profiles.SingleAsync(item => item.Id == profileId, cancellationToken);

        // COR imports must not replace either the registered account email or the
        // student's already saved school email. The parsed COR email is ignored.
        var accountEmail = profile.Email;
        profile.FullName = student.FullName ?? profile.FullName;
        profile.StudentNumber = student.StudentNumber ?? profile.StudentNumber;
        profile.College = student.College ?? profile.College;
        profile.Program = student.Program ?? profile.Program;
        profile.YearLevel = student.YearLevel ?? profile.YearLevel;
        profile.Section = student.Section ?? profile.Section;
        profile.AcademicTerm = student.AcademicTerm ?? profile.AcademicTerm;
        profile.StudentAddress = student.Address ?? profile.StudentAddress;
        profile.Guardian = student.Guardian ?? profile.Guardian;
        profile.Gender = student.Gender ?? profile.Gender;
        profile.DateOfBirth = student.DateOfBirth ?? profile.DateOfBirth;
        if (string.IsNullOrWhiteSpace(profile.DisplayName))
            profile.DisplayName = student.FirstName ?? student.FullName;
        profile.Email = accountEmail;

        await db.SaveChangesAsync(cancellationToken);
        await RefreshAsync(referenceDate, cancellationToken);
    }

    public async Task SaveProfileAsync(
        StudentProfile student, CommuteLocationSettings locations, DateOnly referenceDate,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var profile = await db.Profiles.SingleAsync(item => item.Id == profileId, cancellationToken);

        profile.FullName = student.FullName;
        profile.DisplayName = student.FirstName;
        profile.StudentEmail = student.Email;
        profile.StudentNumber = student.StudentNumber;
        profile.College = student.College;
        profile.Program = student.Program;
        profile.YearLevel = student.YearLevel;
        profile.AcademicTerm = student.AcademicTerm;
        profile.StudentAddress = student.Address;
        profile.Guardian = student.Guardian;
        profile.Gender = student.Gender;
        profile.DateOfBirth = student.DateOfBirth;
        profile.Phone = student.Phone;

        if (!string.Equals(profile.HomeAddress, locations.HomeAddress, StringComparison.Ordinal))
        {
            profile.HomeLatitude = null;
            profile.HomeLongitude = null;
        }
        if (!string.Equals(profile.SchoolAddress, locations.SchoolAddress, StringComparison.Ordinal))
        {
            profile.SchoolLatitude = null;
            profile.SchoolLongitude = null;
        }
        profile.HomeAddress = locations.HomeAddress;
        profile.SchoolAddress = locations.SchoolAddress;
        profile.LeaveReminderEnabled = locations.LeaveReminderEnabled;

        await db.SaveChangesAsync(cancellationToken);
        state.SetEstimatedTravelMinutes(null);
        await RefreshAsync(referenceDate, cancellationToken);
    }

    public async Task SaveScheduleItemAsync(
        ScheduleItem item, DateOnly date, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var start = CombineDateAndTime(date, item.StartTime);
        var end = CombineDateAndTime(date, item.EndTime);

        ScheduleRecord record;
        if (int.TryParse(item.Id, out var id))
        {
            record = await db.Schedule.SingleOrDefaultAsync(
                row => row.Id == id && row.ProfileId == profileId, cancellationToken)
                ?? throw new InvalidOperationException("That class no longer exists in the database.");
        }
        else
        {
            record = new ScheduleRecord
            {
                ProfileId = profileId,
                CourseCode = item.CourseCode,
                Title = item.Title,
                Location = item.Location,
                Instructor = item.Instructor,
                Mode = item.Mode,
                ColorCode = item.ColorCode
            };
            db.Schedule.Add(record);
        }

        record.StartsAt = start;
        record.EndsAt = end;
        record.CourseCode = item.CourseCode;
        record.Title = item.Title;
        record.Location = item.Location;
        record.Instructor = item.Instructor;
        record.Mode = item.Mode;
        record.ColorCode = item.ColorCode;
        record.MeetingLink = item.Link;
        record.ReminderEnabled = item.ReminderEnabled;
        record.Cfn = item.Cfn;
        record.Section = item.Section;
        record.Units = item.Units;
        record.Days = NormalizeDays(item.Days)
            ?? (item.ScheduledDate is null ? $"|{date.DayOfWeek.ToString()[..3]}|" : null);
        record.MeetingTimes = item.MeetingTimes;

        await db.SaveChangesAsync(cancellationToken);
        await RefreshAsync(date, cancellationToken);
    }

    public async Task SaveImportedScheduleAsync(
        IEnumerable<ScheduleItem> items, DateOnly referenceDate, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var imported = items.ToList();

        // Importing a COR replaces the complete saved timetable for this profile.
        // The deletes and inserts are queued together and applied by one SaveChangesAsync
        // call, which EF sends inside a single transaction. An explicit BeginTransaction
        // would be rejected by the retrying execution strategy configured in AddAwykenData.
        var currentSchedule = await db.Schedule
            .Where(row => row.ProfileId == profileId)
            .ToListAsync(cancellationToken);
        db.Schedule.RemoveRange(currentSchedule);

        foreach (var item in imported)
        {
            var start = CombineDateAndTimeOrDefault(referenceDate, item.StartTime);
            var end = CombineDateAndTimeOrDefault(referenceDate, item.EndTime, start);
            var record = new ScheduleRecord
            {
                ProfileId = profileId,
                StartsAt = start,
                EndsAt = end,
                CourseCode = item.CourseCode,
                Title = item.Title,
                Location = item.Location,
                Instructor = item.Instructor,
                Mode = item.Mode,
                ColorCode = item.ColorCode
            };

            record.StartsAt = start;
            record.EndsAt = end;
            record.CourseCode = item.CourseCode;
            record.Title = item.Title;
            record.Location = item.Location;
            record.Instructor = item.Instructor;
            record.Mode = item.Mode;
            record.ColorCode = item.ColorCode;
            record.Cfn = item.Cfn;
            record.Section = item.Section;
            record.Units = item.Units;
            record.Days = NormalizeDays(item.Days);
            record.MeetingTimes = item.MeetingTimes;
            record.MeetingLink = item.Link;
            record.ReminderEnabled = item.ReminderEnabled;
            db.Schedule.Add(record);
        }

        await db.SaveChangesAsync(cancellationToken);
        await RefreshAsync(referenceDate, cancellationToken);
    }

    public async Task DeleteScheduleItemAsync(
        string id, DateOnly date, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        if (!int.TryParse(id, out var parsedId))
            return;

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var record = await db.Schedule.SingleOrDefaultAsync(
            row => row.Id == parsedId && row.ProfileId == profileId, cancellationToken);
        if (record is not null)
        {
            db.Schedule.Remove(record);
            await db.SaveChangesAsync(cancellationToken);
        }

        await RefreshAsync(date, cancellationToken);
    }

    public async Task SaveCourseNoteAsync(string scheduleId, DateOnly classDate, string text, string? reminder, bool remindMe,
        string createdAtText, string? attendanceStatus, byte[]? imageData, string? imageContentType,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        if (!int.TryParse(scheduleId, out var parsedId))
            throw new InvalidOperationException("Save the class before adding a note.");

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var schedule = await db.Schedule.SingleAsync(
            row => row.Id == parsedId && row.ProfileId == profileId, cancellationToken);
        var note = await db.Courses.SingleOrDefaultAsync(row =>
            row.ProfileId == profileId && row.ScheduleRecordId == parsedId
            && row.ClassDate == classDate.ToDateTime(TimeOnly.MinValue), cancellationToken);

        if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(reminder) && !remindMe
            && string.IsNullOrWhiteSpace(attendanceStatus) && imageData is null)
        {
            if (note is not null)
            {
                db.Courses.Remove(note);
                await db.SaveChangesAsync(cancellationToken);
            }
            return;
        }

        if (note is null)
        {
            note = new CourseNoteRecord
            {
                ProfileId = profileId,
                ScheduleRecordId = parsedId,
                ClassDate = classDate.ToDateTime(TimeOnly.MinValue),
                ClassTimeText = $"{schedule.StartsAt.ToString("h:mm tt", CultureInfo.InvariantCulture)} – {schedule.EndsAt.ToString("h:mm tt", CultureInfo.InvariantCulture)}",
                CreatedAtText = createdAtText,
                CourseCode = schedule.CourseCode,
                CourseTitle = schedule.Title
            };
            db.Courses.Add(note);
        }

        note.Text = text;
        note.Reminder = reminder;
        note.RemindMe = remindMe;
        note.CreatedAtText = createdAtText;
        note.ClassTimeText = $"{schedule.StartsAt.ToString("h:mm tt", CultureInfo.InvariantCulture)} – {schedule.EndsAt.ToString("h:mm tt", CultureInfo.InvariantCulture)}";
        var today = DateOnly.FromDateTime(DateTime.Today);
        note.AttendanceStatus = classDate > today
            ? null
            : !string.IsNullOrWhiteSpace(note.AttendanceStatus) ? note.AttendanceStatus : attendanceStatus;
        note.CourseCode = schedule.CourseCode;
        note.CourseTitle = schedule.Title;
        note.ImageData = imageData;
        note.ImageContentType = imageContentType;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CourseNoteRecord>> GetCourseNotesAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        return await db.Courses.AsNoTracking()
            .Where(note => note.ProfileId == profileId)
            .OrderByDescending(note => note.ClassDate)
            .ThenByDescending(note => note.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AttendanceSummaryRecord>> GetAttendanceSummaryAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var notes = await db.Courses.AsNoTracking()
            .Where(note => note.ProfileId == profileId && note.AttendanceStatus != null)
            .OrderBy(note => note.ClassDate)
            .ToListAsync(cancellationToken);
        var schedules = await db.Schedule.AsNoTracking().Where(row => row.ProfileId == profileId)
            .Select(row => new { row.Id, row.TermId })
            .ToDictionaryAsync(row => row.Id, row => row.TermId, cancellationToken);
        var terms = await db.AcademicTerms.AsNoTracking()
            .Select(term => new { term.Id, term.SchoolYear, term.Semester, term.StartDate, term.EndDate })
            .ToListAsync(cancellationToken);

        return notes.Select(note =>
        {
            var classDate = DateOnly.FromDateTime(note.ClassDate);
            var term = schedules.TryGetValue(note.ScheduleRecordId, out var termId) && termId is int id
                ? terms.FirstOrDefault(item => item.Id == id)
                : null;
            term ??= terms.FirstOrDefault(item => item.StartDate <= classDate && item.EndDate >= classDate);
            return new AttendanceSummaryRecord(note.CourseCode, note.CourseTitle, classDate,
                note.AttendanceStatus!, term?.SchoolYear, term?.Semester);
        }).ToList();
    }

    public async Task<IReadOnlyList<ScheduleItem>> GetAllScheduleItemsAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var rows = await db.Schedule.AsNoTracking().Where(row => row.ProfileId == profileId)
            .OrderBy(row => row.StartsAt).ToListAsync(cancellationToken);
        return rows.Select(ToScheduleItem).ToList();
    }

    public async Task<CourseNoteRecord?> GetCourseNoteAsync(string scheduleId, DateOnly classDate,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        if (!int.TryParse(scheduleId, out var parsedId)) return null;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        return await db.Courses.AsNoTracking().SingleOrDefaultAsync(note =>
            note.ProfileId == profileId && note.ScheduleRecordId == parsedId
            && note.ClassDate == classDate.ToDateTime(TimeOnly.MinValue), cancellationToken);
    }

    public async Task UpdateCourseNoteAsync(int noteId, string text, string? reminder, bool remindMe, string createdAtText,
        string? attendanceStatus, byte[]? imageData, string? imageContentType,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var note = await db.Courses.SingleOrDefaultAsync(
            row => row.Id == noteId && row.ProfileId == profileId, cancellationToken)
            ?? throw new InvalidOperationException("That course note could not be found.");

        // Update this occurrence row only; its course, date, and scheduled time remain attached.
        note.Text = text;
        note.Reminder = reminder;
        note.RemindMe = remindMe;
        note.CreatedAtText = createdAtText;
        var classDate = DateOnly.FromDateTime(note.ClassDate);
        var today = DateOnly.FromDateTime(DateTime.Today);
        note.AttendanceStatus = classDate > today
            ? null
            : !string.IsNullOrWhiteSpace(note.AttendanceStatus) ? note.AttendanceStatus : attendanceStatus;
        note.ImageData = imageData;
        note.ImageContentType = imageContentType;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<StudentIncentiveRecord>> GetStudentIncentivesAsync(
        int scheduleRecordId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        return await db.StudentIncentives.AsNoTracking()
            .Where(item => item.ProfileId == profileId && item.ScheduleRecordId == scheduleRecordId)
            .OrderByDescending(item => item.CreatedAt).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<int, int>> GetStudentIncentiveTotalsAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var totals = await db.StudentIncentives.AsNoTracking()
            .Where(item => item.ProfileId == profileId)
            .GroupBy(item => item.ScheduleRecordId)
            .Select(group => new { ScheduleRecordId = group.Key, Points = group.Sum(item => item.Points) })
            .ToListAsync(cancellationToken);
        return totals.ToDictionary(item => item.ScheduleRecordId, item => item.Points);
    }

    public async Task AddStudentIncentiveAsync(int scheduleRecordId, string teacherPin, int points,
        string reason, CancellationToken cancellationToken = default)
    {
        if (!await ValidateTeacherPinAsync(scheduleRecordId, teacherPin, cancellationToken))
            throw new UnauthorizedAccessException("The teacher password is incorrect.");
        if (points < 1 || points > 1000)
            throw new ArgumentOutOfRangeException(nameof(points), "Points must be between 1 and 1000.");
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 300)
            throw new ArgumentException("Enter a reason of up to 300 characters.", nameof(reason));

        await InitializeAsync(cancellationToken);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var profileId = await GetCurrentProfileIdAsync(db, cancellationToken);
        var schedule = await db.Schedule.AsNoTracking().SingleOrDefaultAsync(
            row => row.Id == scheduleRecordId && row.ProfileId == profileId, cancellationToken)
            ?? throw new InvalidOperationException("That subject is no longer on this COR.");
        db.StudentIncentives.Add(new StudentIncentiveRecord
        {
            ProfileId = profileId,
            ScheduleRecordId = schedule.Id,
            CourseCode = schedule.CourseCode,
            CourseTitle = schedule.Title,
            Points = points,
            Reason = reason.Trim(),
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private static ScheduleItem ToScheduleItem(ScheduleRecord row)
    {
        var initials = string.Join("", row.Instructor
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Take(2)
            .Select(part => char.ToUpperInvariant(part[0])));

        return new ScheduleItem(
            row.Id.ToString(CultureInfo.InvariantCulture),
            row.CourseCode,
            row.Title,
            row.StartsAt.ToString("h:mm tt", CultureInfo.InvariantCulture),
            row.EndsAt.ToString("h:mm tt", CultureInfo.InvariantCulture),
            row.Location,
            row.Instructor,
            initials,
            row.Mode,
            string.Equals(row.ColorCode, "#5268ca", StringComparison.OrdinalIgnoreCase)
                ? ScheduleColorPalette.ForRecordId(row.Id)
                : row.ColorCode,
            row.MeetingLink,
            row.Cfn,
            row.Section,
            row.Units,
            row.Days?.Replace("|", ", ").Trim(' ', ','),
            row.MeetingTimes,
            row.Days is null ? DateOnly.FromDateTime(row.StartsAt) : null,
            row.Notes,
            row.AttendanceStatus,
            row.ReminderEnabled);
    }

    private static DateTime CombineDateAndTimeOrDefault(DateOnly date, string time, DateTime? fallback = null)
    {
        if (DateTime.TryParseExact(time, ["h:mm tt", "H:mm"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsedTime))
            return date.ToDateTime(TimeOnly.FromDateTime(parsedTime));

        return fallback ?? date.ToDateTime(TimeOnly.MinValue);
    }

    private static string? NormalizeDays(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var names = value.Split([',', '|', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Length >= 3 ? part[..3] : part)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return $"|{string.Join('|', names)}|";
    }

    private static DateTime CombineDateAndTime(DateOnly date, string time)
    {
        if (!DateTime.TryParseExact(time, ["h:mm tt", "H:mm"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsedTime))
            throw new InvalidOperationException($"The class time '{time}' is not valid.");

        return date.ToDateTime(TimeOnly.FromDateTime(parsedTime));
    }
}
