using RenzoBackend.Data;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Auth;
using Microsoft.EntityFrameworkCore;

namespace RenzoBackend.Services.Users;

/// <summary>
/// Service for creating, updating, and deleting user records.
/// </summary>
public class UserCommandService
{
    private readonly AppDbContext _db;
    private readonly PasswordService _passwordService;
    private readonly OpdsPathGenerator _opdsPathGenerator;
    private readonly UserQueryService _userQueryService;

    public UserCommandService(AppDbContext db, PasswordService passwordService, OpdsPathGenerator opdsPathGenerator, UserQueryService userQueryService)
    {
        _db = db;
        _passwordService = passwordService;
        _opdsPathGenerator = opdsPathGenerator;
        _userQueryService = userQueryService;
    }

    /// <summary>
    /// Why <paramref name="username"/> can't be used, or null when it can. The
    /// name becomes the user's library folder ({library}/{username}/…), so it
    /// must be one plain folder name: a "/" or ".." would put that user's series
    /// inside another user's folder, where every path check passes because the
    /// files really are "inside the series folder".
    /// </summary>
    public static string? UsernameProblem(string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return "Username is required";
        if (username.Length < 3 || username.Length > 32)
            return "Username must be between 3 and 32 characters";
        if (username != username.Trim() || username.EndsWith('.')
            || username.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0
            || username.Any(char.IsControl) || username.Contains(".."))
            return "Username can't contain / \\ : * ? \" < > |, \"..\", control characters, or start or end with a space or end with a dot";
        return null;
    }

    /// <summary>
    /// Why <paramref name="username"/> can't be a NEW user's name because a
    /// folder of that name (any case) already sits at the top of the library
    /// and holds files, or null when it can. The name becomes the user's library
    /// root, and folders resolve case-insensitively, so a user named "manga" next
    /// to an unowned "Manga/" tree would own those files. An empty folder is fine.
    /// Fails closed when the library can't be listed.
    /// </summary>
    public static string? LibraryFolderTwinProblem(string? storageRoot, string username)
    {
        if (string.IsNullOrEmpty(storageRoot) || !Directory.Exists(storageRoot))
            return null;
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(storageRoot))
            {
                string name = Path.GetFileName(dir);
                if (string.Equals(name, username, StringComparison.OrdinalIgnoreCase)
                    && Directory.EnumerateFileSystemEntries(dir).Any())
                    return $"The library already has a folder named \"{name}\" with files in it, and a user's name becomes their library folder. Pick another username, or move that folder first.";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "Couldn't check the library folder for a folder with that name; try again.";
        }
        return null;
    }

    /// <summary>
    /// Creates a new user with an auto-generated OPDS path.
    /// </summary>
    public async Task<UserEntity> CreateUserAsync(string username, UserLevel level, CancellationToken token = default)
    {
        // If trying to create an Owner, ensure one doesn't already exist
        if (level == UserLevel.Owner && await _userQueryService.OwnerExistsAsync(token))
            throw new InvalidOperationException("An owner already exists. Only one owner is allowed.");

        string opdsPath = await _opdsPathGenerator.GenerateUniquePathAsync();

        var user = new UserEntity
        {
            Id = Guid.NewGuid(),
            Username = username,
            Level = level,
            OpdsPath = opdsPath,
            CreatedAt = DateTime.UtcNow,
            IsActive = true
        };

        _db.Users.Add(user);
        await _db.SaveChangesAsync(token);
        return user;
    }

    /// <summary>
    /// Sets a user's password (hashes and stores it).
    /// </summary>
    public async Task SetPasswordAsync(UserEntity user, string password, CancellationToken token = default)
    {
        user.PasswordHash = _passwordService.HashPassword(password, out string salt);
        user.Salt = salt;
        user.PasswordSetToken = null; // Clear any pending invite token
        // Access tokens minted under the old password stop working (see AuthMiddleware).
        user.SecurityStamp++;
        await _db.SaveChangesAsync(token);
    }

    /// <summary>
    /// Changes a user's password after verifying current password.
    /// </summary>
    public async Task<bool> ChangePasswordAsync(UserEntity user, string currentPassword, string newPassword, CancellationToken token = default)
    {
        // The passed-in entity is loaded by the auth middleware in a SEPARATE DI
        // scope, so it isn't tracked by this request-scoped _db — modifying it and
        // calling SaveChanges here persisted nothing (the change silently no-op'd and
        // the old password kept working). Re-load the user in THIS context so the
        // update actually writes.
        UserEntity? dbUser = await _db.Users.FirstOrDefaultAsync(u => u.Id == user.Id, token);
        if (dbUser == null)
            return false;

        if (string.IsNullOrWhiteSpace(dbUser.PasswordHash) || string.IsNullOrWhiteSpace(dbUser.Salt))
            return false;

        if (!_passwordService.VerifyPassword(currentPassword, dbUser.PasswordHash, dbUser.Salt))
            return false;

        dbUser.PasswordHash = _passwordService.HashPassword(newPassword, out string salt);
        dbUser.Salt = salt;
        dbUser.SecurityStamp++;
        await _db.SaveChangesAsync(token);
        // The caller re-mints this device's access token from its entity.
        user.SecurityStamp = dbUser.SecurityStamp;
        return true;
    }

    /// <summary>
    /// Updates user fields (level, active status, avatar, email).
    /// Email: null = unchanged, empty/whitespace = cleared.
    /// </summary>
    public async Task UpdateUserAsync(UserEntity user, UserLevel? level = null, bool? isActive = null,
        byte[]? avatarBlob = null, string? avatarContentType = null, bool? removeAvatar = null,
        string? email = null, string? preferences = null,
        CancellationToken token = default)
    {
        // If promoting a user to Owner, ensure one doesn't already exist
        if (level == UserLevel.Owner && await _userQueryService.OwnerExistsAsync(token))
            throw new InvalidOperationException("An owner already exists. Only one owner is allowed.");

        // Operate on an entity TRACKED by this DbContext so SaveChanges persists.
        // Callers such as PUT /api/auth/me pass the HttpContext.Items["User"] entity,
        // which the auth middleware loaded in a different DI scope — modifying that
        // directly saved nothing (email/avatar edits silently no-op'd).
        UserEntity target = _db.Users.Local.FirstOrDefault(u => u.Id == user.Id)
                            ?? await _db.Users.FirstOrDefaultAsync(u => u.Id == user.Id, token)
                            ?? user;

        if (level.HasValue && target.Level != level.Value)
        {
            target.Level = level.Value;
            // An invite/reset link issued at the old level was authorised for that
            // level: an Admin may reset a Manager, but once the Owner promotes that
            // Manager to Admin the link the Admin holds must not still work.
            target.PasswordSetToken = null;
            target.PasswordSetTokenExpiresAt = null;
            // A demoted account must not keep acting on a token minted at the
            // higher level until it expires.
            target.SecurityStamp++;
        }

        if (isActive.HasValue)
        {
            // Deactivation already 401s every request; the bump makes sure the
            // same old tokens don't come back to life on reactivation.
            if (target.IsActive && !isActive.Value)
                target.SecurityStamp++;
            target.IsActive = isActive.Value;
        }

        if (email != null)
        {
            string? newEmail = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
            if (!string.Equals(newEmail, target.Email, StringComparison.OrdinalIgnoreCase))
            {
                // A reset link already mailed to the old address stops working.
                target.PasswordResetTokenHash = null;
                target.PasswordResetExpiresAt = null;
            }
            target.Email = newEmail;
        }

        if (preferences != null)
            target.Preferences = MergePreferences(target.Preferences, preferences);

        if (removeAvatar == true)
        {
            target.AvatarBlob = null;
            target.AvatarContentType = null;
        }
        else if (avatarBlob != null)
        {
            target.AvatarBlob = avatarBlob;
            target.AvatarContentType = avatarContentType;
        }

        await _db.SaveChangesAsync(token);

        // Mirror the saved values back onto the caller's instance so its response
        // DTO reflects the update even when it passed a detached entity.
        if (!ReferenceEquals(target, user))
        {
            user.Level = target.Level;
            user.IsActive = target.IsActive;
            user.SecurityStamp = target.SecurityStamp;
            user.Email = target.Email;
            user.Preferences = target.Preferences;
            user.AvatarBlob = target.AvatarBlob;
            user.AvatarContentType = target.AvatarContentType;
        }
    }

    /// <summary>
    /// Deletes a user from the database.
    /// </summary>
    public async Task DeleteUserAsync(UserEntity user, CancellationToken token = default)
    {
        _db.Users.Remove(user);
        await _db.SaveChangesAsync(token);
    }

    /// <summary>
    /// Promotes a user to owner. Used during initial setup when claiming auto-created users.
    /// </summary>
    public async Task PromoteToOwnerAsync(UserEntity user, CancellationToken token = default)
    {
        if (await _userQueryService.OwnerExistsAsync(token))
            throw new InvalidOperationException("An owner already exists. Only one owner is allowed.");

        user.Level = UserLevel.Owner;
        user.SecurityStamp++;
        await _db.SaveChangesAsync(token);
    }

    /// <summary>
    /// Updates the user's last login timestamp.
    /// </summary>
    public async Task UpdateLastLoginAsync(UserEntity user, CancellationToken token = default)
    {
        user.LastLoginAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(token);
    }

    /// <summary>
    /// Stores a refresh token hash for remember-me functionality.
    /// </summary>
    public async Task StoreRefreshTokenAsync(UserEntity user, string refreshTokenHash, DateTime expiresAt, CancellationToken token = default)
    {
        user.RefreshTokenHash = refreshTokenHash;
        user.RefreshTokenExpiresAt = expiresAt;
        await _db.SaveChangesAsync(token);
    }

    /// <summary>
    /// Clears the stored refresh token (for logout).
    /// </summary>
    public async Task ClearRefreshTokenAsync(UserEntity user, CancellationToken token = default)
    {
        // Same detached-entity hazard as UpdateUserAsync above: POST /api/auth/logout
        // passes the HttpContext.Items["User"] entity, which the auth middleware loaded
        // in a different DI scope — clearing fields on it directly saved nothing, so the
        // refresh token stayed valid server-side after "logout".
        UserEntity target = _db.Users.Local.FirstOrDefault(u => u.Id == user.Id)
                            ?? await _db.Users.FirstOrDefaultAsync(u => u.Id == user.Id, token)
                            ?? user;

        target.RefreshTokenHash = null;
        target.RefreshTokenExpiresAt = null;
        await _db.SaveChangesAsync(token);

        if (!ReferenceEquals(target, user))
        {
            user.RefreshTokenHash = null;
            user.RefreshTokenExpiresAt = null;
        }
    }

    /// <summary>
    /// Regenerates a user's OPDS path to a new unique value.
    /// </summary>
    public async Task<string> RegenerateOpdsPathAsync(UserEntity user, CancellationToken token = default)
    {
        string newPath = await _opdsPathGenerator.GenerateUniquePathAsync();
        user.OpdsPath = newPath;
        await _db.SaveChangesAsync(token);
        return newPath;
    }

    /// <summary>
    /// Applies a preferences write on top of the stored blob, key by key: keys
    /// sent replace their stored value, a key sent as null is removed, and keys
    /// not sent are kept. Replacing the whole blob let any client holding an
    /// older copy (a tab left open) switch settings back, auto-buy included
    /// (review finding 7, 2026-11-28). A blank write still clears everything;
    /// anything that is not a JSON object is stored as sent, as before.
    /// </summary>
    internal static string? MergePreferences(string? stored, string incoming)
    {
        if (string.IsNullOrWhiteSpace(incoming))
            return null;
        System.Text.Json.Nodes.JsonObject? update;
        try { update = System.Text.Json.Nodes.JsonNode.Parse(incoming) as System.Text.Json.Nodes.JsonObject; }
        catch (System.Text.Json.JsonException) { update = null; }
        if (update is null)
            return incoming;
        System.Text.Json.Nodes.JsonObject merged;
        try
        {
            merged = string.IsNullOrWhiteSpace(stored)
                ? new()
                : System.Text.Json.Nodes.JsonNode.Parse(stored) as System.Text.Json.Nodes.JsonObject ?? new();
        }
        catch (System.Text.Json.JsonException)
        {
            merged = new(); // an unreadable stored blob gives way to the write
        }
        foreach ((string key, System.Text.Json.Nodes.JsonNode? value) in update.ToList())
        {
            update.Remove(key);
            if (value is null) merged.Remove(key);
            else merged[key] = value;
        }
        return merged.ToJsonString();
    }
}
