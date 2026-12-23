using System.Text.Json.Nodes;
using RenzoBackend.Models.Database;

namespace RenzoBackend.Extensions;

/// <summary>
/// Priority-system preferences (default source order, the redownload-on-upgrade
/// toggle) are per-user, not instance-wide — each user's own library, own
/// sources, own opinion on which source wins. They live in the same
/// <see cref="UserEntity.Preferences"/> JSON blob the frontend already uses for
/// theme (see RenzoFrontend's theme-prefs.ts), under two extra top-level keys.
/// Reads/writes go through a loose <see cref="JsonNode"/> merge — NOT a
/// strongly-typed round-trip — so writing here never clobbers theme (or any
/// other future) keys already in the blob, and reading here never breaks on a
/// blob shaped for a different, unrelated set of keys.
/// </summary>
public static class UserPriorityPrefsExtensions
{
    private const string OrderKey = "defaultSourcePriorityOrder";
    private const string EnabledKey = "redownloadFromHigherPrioritySources";

    /// <summary>Global default source-priority order, by provider display name
    /// (lowest index = highest priority). Empty = not configured.</summary>
    public static string[] GetDefaultSourcePriorityOrder(this UserEntity user)
    {
        if ((Parse(user.Preferences) as JsonObject)?[OrderKey] is JsonArray arr)
            return arr.Select(n => (string?)n).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToArray();
        return [];
    }

    /// <summary>Whether this user's series re-download a chapter from a
    /// higher-priority source that has it. On unless the user turned it off
    /// (owner, 2026-12-23), and only ever used when the server allows it.</summary>
    public static bool GetRedownloadFromHigherPrioritySources(this UserEntity user)
        => Bool(user.Preferences, EnabledKey, true);

    /// <summary>
    /// Priority upgrades for a series owned by <paramref name="ownerId"/>: the
    /// server's switch first (it is the operator's storage), then the owner's
    /// own choice. An ownerless series follows the server alone.
    /// </summary>
    public static async Task<bool> RedownloadFromTopSourceAsync(RenzoBackend.Data.AppDbContext db,
        RenzoBackend.Services.Settings.SettingsService settings, Guid ownerId, CancellationToken token)
    {
        if (!(await settings.GetSettingsAsync(token).ConfigureAwait(false)).RedownloadFromTopSource)
            return false;
        if (ownerId == Guid.Empty)
            return true;
        UserEntity? owner = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .FirstOrDefaultAsync(db.Users, u => u.Id == ownerId, token).ConfigureAwait(false);
        return owner?.GetRedownloadFromHigherPrioritySources() ?? true;
    }

    private const string ReplacePermanentKey = "replacePermanentCopies";

    /// <summary>The user's own "replace permanent copies" choice: off until
    /// they turn it on (owner, 2026-12-23), and only used when the server offers it.</summary>
    public static bool GetReplacePermanentCopies(this UserEntity user)
        => Bool(user.Preferences, ReplacePermanentKey, false);

    /// <summary>
    /// Whether a top source may replace a permanent (storage) source's copy for
    /// a series owned by <paramref name="ownerId"/>: upgrades must be on
    /// (<see cref="RedownloadFromTopSourceAsync"/>), the server must offer it,
    /// and the series owner must have turned it on. Ownerless series (sign-in
    /// off, nobody to opt in): the server switch alone.
    /// </summary>
    public static async Task<bool> ReplacePermanentCopiesAsync(RenzoBackend.Data.AppDbContext db,
        RenzoBackend.Services.Settings.SettingsService settings, Guid ownerId, CancellationToken token)
    {
        if (!(await settings.GetSettingsAsync(token).ConfigureAwait(false)).ReplacePermanentCopies)
            return false;
        if (!await RedownloadFromTopSourceAsync(db, settings, ownerId, token).ConfigureAwait(false))
            return false;
        if (ownerId == Guid.Empty)
            return true;
        UserEntity? owner = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .FirstOrDefaultAsync(db.Users, u => u.Id == ownerId, token).ConfigureAwait(false);
        return owner?.GetReplacePermanentCopies() ?? false;
    }

    /// <summary>Merges the given field(s) into the user's preferences JSON and
    /// returns the new blob string to assign to <see cref="UserEntity.Preferences"/>
    /// — every other key already present (theme, onboarding, ...) is preserved
    /// untouched. Pass null for a field to leave it as-is.</summary>
    public static string SetPriorityPrefs(this UserEntity user, string[]? order = null, bool? enabled = null)
    {
        JsonObject obj = Parse(user.Preferences) as JsonObject ?? [];
        if (order != null)
            obj[OrderKey] = new JsonArray(order.Select(s => (JsonNode?)s).ToArray());
        if (enabled != null)
            obj[EnabledKey] = enabled.Value;
        return obj.ToJsonString();
    }

    private const string AutoBuyKey = "autoBuyPaidChapters";

    /// <summary>Account-wide auto-buy of paid chapters reached in the reader
    /// (a series can override it). Off unless turned on.</summary>
    public static bool GetAutoBuyPaidChapters(this UserEntity user)
        => Bool(user.Preferences, AutoBuyKey, false);

    public const string AutoBuyMaxCoinsKey = "autoBuyMaxCoins";
    public const string AutoBuyMaxPerDayKey = "autoBuyMaxPerDay";
    public const int DefaultAutoBuyMaxCoins = 100;
    public const int DefaultAutoBuyMaxPerDay = 20;

    /// <summary>Most coins auto-buy may spend on one chapter (finding 89). Defaults to 100.</summary>
    public static int GetAutoBuyMaxCoins(this UserEntity user) => PositiveInt(user.Preferences, AutoBuyMaxCoinsKey, DefaultAutoBuyMaxCoins);

    /// <summary>Most chapters auto-buy may buy in 24 hours (finding 89). Defaults to 20.</summary>
    public static int GetAutoBuyMaxPerDay(this UserEntity user) => PositiveInt(user.Preferences, AutoBuyMaxPerDayKey, DefaultAutoBuyMaxPerDay);

    private static int PositiveInt(string? json, string key, int fallback)
    {
        try
        {
            int? v = Parse(json)?[key]?.GetValue<int?>();
            return v is > 0 ? v.Value : fallback;
        }
        catch (Exception) { return fallback; } // a string or a fraction stored by hand
    }

    // Preferences are client-written JSON: a non-object blob or a non-bool value
    // must read as the default, never throw (it broke every scan of that user's series).
    private static bool Bool(string? json, string key, bool fallback) =>
        (Parse(json) as JsonObject)?[key] is JsonValue v && v.TryGetValue(out bool b) ? b : fallback;

    private static JsonNode? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try { return JsonNode.Parse(json); }
        catch { return null; }
    }
}
