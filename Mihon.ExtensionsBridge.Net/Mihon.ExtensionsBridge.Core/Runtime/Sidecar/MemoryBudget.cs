namespace Mihon.ExtensionsBridge.Core.Runtime.Sidecar
{
    /// <summary>
    /// Whether the host has room for one more account sidecar. This replaces the
    /// container's memory cap as the limiter (owner decision 2026-12-31), so it
    /// is read live from the host and grows with it:
    ///
    ///  * a share of the host's RAM is allowed for account instances
    ///    (RENZO_SIDECAR_MEMORY_PERCENT, default 40), each costed at its -Xmx
    ///    plus what its browser takes (RENZO_SIDECAR_BROWSER_MB, default 1024);
    ///  * and the host must have that much available right now, plus a reserve
    ///    (RENZO_MEMORY_RESERVE_MB, default 2048), so a busy host is never
    ///    pushed into swap: that is how the host died on 2026-11 (loadavg 554).
    ///
    /// RENZO_SIDECAR_MAX_USER_INSTANCES caps the count outright (default 8).
    /// </summary>
    public static class MemoryBudget
    {
        public enum Verdict { Fits, OverBudget, HostLow, AtCap }

        private static int Env(string name, int fallback) =>
            int.TryParse(Environment.GetEnvironmentVariable(name), out int v) && v > 0 ? v : fallback;

        public static int MaxInstances => Env("RENZO_SIDECAR_MAX_USER_INSTANCES", 8);

        /// <summary>What one instance is counted at, in MB.</summary>
        public static long CostMb(string maxHeap) => HeapMb(maxHeap) + Env("RENZO_SIDECAR_BROWSER_MB", 1024);

        public static Verdict RoomFor(string maxHeap, int runningAccountInstances)
        {
            (long totalMb, long availableMb) = ReadHost();
            return Decide(CostMb(maxHeap), runningAccountInstances, totalMb, availableMb,
                Env("RENZO_SIDECAR_MEMORY_PERCENT", 40), Env("RENZO_MEMORY_RESERVE_MB", 2048), MaxInstances);
        }

        /// <summary>The rule, pure for tests. Unknown host memory (0) only applies the count cap.</summary>
        public static Verdict Decide(long costMb, int running, long totalMb, long availableMb, int percent, int reserveMb, int maxInstances)
        {
            if (running >= maxInstances)
                return Verdict.AtCap;
            if (totalMb <= 0)
                return Verdict.Fits;
            if ((running + 1) * costMb > totalMb * percent / 100)
                return Verdict.OverBudget;
            if (availableMb > 0 && availableMb < costMb + reserveMb)
                return Verdict.HostLow;
            return Verdict.Fits;
        }

        /// <summary>How many account instances this host allows at most (for the health page).</summary>
        public static int Capacity(string maxHeap)
        {
            (long totalMb, _) = ReadHost();
            int byMemory = totalMb <= 0 ? MaxInstances : (int)(totalMb * Env("RENZO_SIDECAR_MEMORY_PERCENT", 40) / 100 / CostMb(maxHeap));
            return Math.Min(MaxInstances, byMemory);
        }

        /// <summary>MemTotal and MemAvailable from /proc/meminfo, in MB (0 when unreadable).</summary>
        public static (long TotalMb, long AvailableMb) ReadHost()
        {
            try
            {
                long total = 0, available = 0;
                foreach (string line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:")) total = Kb(line) / 1024;
                    else if (line.StartsWith("MemAvailable:")) available = Kb(line) / 1024;
                }
                return (total, available);
            }
            catch { return (0, 0); }

            static long Kb(string line) => long.TryParse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], out long v) ? v : 0;
        }

        /// <summary>"768m" / "2g" / "1500M" as MB.</summary>
        internal static long HeapMb(string maxHeap)
        {
            string s = maxHeap.Trim().ToLowerInvariant();
            if (s.Length == 0) return 1024;
            char unit = s[^1];
            string num = char.IsDigit(unit) ? s : s[..^1];
            if (!long.TryParse(num, out long n)) return 1024;
            return unit switch { 'g' => n * 1024, 'k' => n / 1024, 'm' => n, _ => n / (1024 * 1024) };
        }
    }
}
