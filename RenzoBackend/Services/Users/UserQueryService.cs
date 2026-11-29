using RenzoBackend.Data;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace RenzoBackend.Services.Auth;

/// <summary>
/// Service for querying user data.
/// </summary>
public class UserQueryService
{
    private readonly AppDbContext _db;

    public UserQueryService(AppDbContext db)
    {
        _db = db;
    }

    public async Task<List<UserEntity>> ListUsersAsync(CancellationToken token = default)
    {
        return await _db.Users.OrderBy(u => u.Username).ToListAsync(token);
    }

    public async Task<UserEntity?> GetByIdAsync(Guid id, CancellationToken token = default)
    {
        return await _db.Users.FindAsync(new object[] { id }, token);
    }

    /// <summary>
    /// True when <paramref name="username"/> matches an existing account ignoring
    /// case. Each user's files live under {library}/{username}/ and folders are
    /// resolved case-insensitively, so "levitate" next to "Levitate" would share
    /// one library folder. Compared in memory: SQLite's lower() is ASCII-only.
    /// </summary>
    public async Task<bool> UsernameTakenAsync(string username, CancellationToken token = default)
    {
        List<string> names = await _db.Users.AsNoTracking().Select(u => u.Username).ToListAsync(token);
        return names.Any(n => string.Equals(n, username, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<UserEntity?> GetByUsernameAsync(string username, CancellationToken token = default)
    {
        return await _db.Users.FirstOrDefaultAsync(u => u.Username == username, token);
    }

    /// <summary>
    /// The user an OPDS/MCP path belongs to. With sign-in on, only a strong path
    /// counts: a weak (old two-word) one went through normal sign-in, which
    /// accepts ANY user's token, and the controllers then acted as the path's
    /// owner, so an invited account could reach the owner's MCP tools by trying
    /// the old word list (review finding 96). <paramref name="allowWeak"/> is
    /// true only when sign-in is off, where an old path keeps working.
    /// </summary>
    public async Task<UserEntity?> GetByOpdsPathAsync(string opdsPath, bool allowWeak, CancellationToken token = default)
    {
        if (!allowWeak && !Auth.OpdsPathGenerator.IsStrong(opdsPath))
            return null;
        return await _db.Users.FirstOrDefaultAsync(u => u.OpdsPath == opdsPath, token);
    }

    /// <summary>
    /// Finds an active user by (case-insensitive) email address. Account recovery
    /// is keyed strictly on email — never username, which is publicly visible on
    /// the user-select screen.
    /// </summary>
    public async Task<UserEntity?> GetByEmailAsync(string email, CancellationToken token = default)
    {
        string lowered = email.Trim().ToLowerInvariant();
        if (lowered.Length == 0)
            return null;
        return await _db.Users.FirstOrDefaultAsync(u => u.Email != null && u.Email.ToLower() == lowered, token);
    }

    /// <summary>
    /// Finds the user holding a given (unexpired) password-reset token, by its
    /// stored hash — so the reset flow identifies the account from the token
    /// itself rather than a caller-supplied username.
    /// </summary>
    public async Task<UserEntity?> GetByPasswordResetTokenAsync(string rawToken, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return null;
        string hash = UserInviteService.HashResetToken(rawToken);
        return await _db.Users.FirstOrDefaultAsync(
            u => u.PasswordResetTokenHash == hash
                 && u.PasswordResetExpiresAt != null
                 && u.PasswordResetExpiresAt > DateTime.UtcNow,
            token);
    }

    public async Task<bool> AnyUsersExistAsync(CancellationToken token = default)
    {
        return await _db.Users.AnyAsync(token);
    }

    public async Task<bool> AnyUserHasPasswordAsync(CancellationToken token = default)
    {
        return await _db.Users.AnyAsync(u => !string.IsNullOrWhiteSpace(u.PasswordHash), token);
    }

    public async Task<int> GetUserCountAsync(CancellationToken token = default)
    {
        return await _db.Users.CountAsync(token);
    }

    /// <summary>
    /// Gets the owner user. Used for authorization checks.
    /// </summary>
    public async Task<UserEntity?> GetOwnerAsync(CancellationToken token = default)
    {
        return await _db.Users
            .Where(u => u.Level == UserLevel.Owner)
            .FirstOrDefaultAsync(token);
    }

    /// <summary>
    /// Checks if an owner user already exists.
    /// </summary>
    public async Task<bool> OwnerExistsAsync(CancellationToken token = default)
    {
        return await _db.Users.AnyAsync(u => u.Level == UserLevel.Owner, token);
    }
}