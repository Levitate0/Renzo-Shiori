using Microsoft.Extensions.Logging;

namespace Mihon.ExtensionsBridge.Core.Runtime.Sidecar
{
    /// <summary>
    /// Prepares an account's own sidecar data root before its JVM starts:
    /// the browser install is linked from the shared instance (636 MB, never
    /// written once installed), and extension settings are copied from it on
    /// every start, so every instance runs the extensions the same way. Keys
    /// that can hold a sign-in are never copied and keep the account's own
    /// value; the cookie jar and Cloudflare files are not touched at all.
    /// </summary>
    public static class SidecarInstanceSeed
    {
        private static readonly string[] PrivateKeyParts = { "token", "auth", "session", "cookie", "password", "login" };

        internal static bool IsPrivateKey(string key) =>
            PrivateKeyParts.Any(p => key.Contains(p, StringComparison.OrdinalIgnoreCase));

        public static void Run(string sharedDataRoot, string dataRoot, ILogger logger)
        {
            try
            {
                string jcef = Path.Combine(dataRoot, "jcef");
                string sharedJcef = Path.Combine(sharedDataRoot, "jcef");
                if (!Directory.Exists(jcef) && !File.Exists(jcef) && Directory.Exists(sharedJcef))
                    Directory.CreateSymbolicLink(jcef, sharedJcef);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Could not link the browser install into {Root}: {Msg}", dataRoot, ex.Message);
            }

            string from = Path.Combine(sharedDataRoot, "settings");
            string to = Path.Combine(dataRoot, "settings");
            if (!Directory.Exists(from))
                return;
            Directory.CreateDirectory(to);
            foreach (string sharedFile in Directory.EnumerateFiles(from, "source_*.xml"))
            {
                try
                {
                    string mine = Path.Combine(to, Path.GetFileName(sharedFile));
                    Dictionary<string, string> current = File.Exists(mine) ? SidecarSettingsMigration.Read(mine) : new();
                    Dictionary<string, string> merged = Merge(SidecarSettingsMigration.Read(sharedFile), current);
                    if (!merged.OrderBy(kv => kv.Key).SequenceEqual(current.OrderBy(kv => kv.Key)))
                        SidecarSettingsMigration.Write(mine, merged);
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Extension settings {File} not copied into an account's instance: {Msg}", Path.GetFileName(sharedFile), ex.Message);
                }
            }
        }

        /// <summary>The shared values, except sign-in keys, which keep the account's own.</summary>
        internal static Dictionary<string, string> Merge(Dictionary<string, string> shared, Dictionary<string, string> mine)
        {
            var result = shared.Where(kv => !IsPrivateKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            foreach (var kv in mine.Where(kv => IsPrivateKey(kv.Key)))
                result[kv.Key] = kv.Value;
            return result;
        }
    }
}
