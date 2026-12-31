using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mihon.ExtensionsBridge.Core.Runtime.Sidecar;
using Mihon.ExtensionsBridge.Core.Services;
using Mihon.ExtensionsBridge.Models.Configuration;
using RenzoBackend.Services.SiteAuth;
using System.Xml.Linq;
using Xunit;
using V = Mihon.ExtensionsBridge.Core.Runtime.Sidecar.MemoryBudget.Verdict;

namespace RenzoBackend.Tests;

/// <summary>
/// Site logins are per account (owner decision 2026-12-31): an account with
/// logins runs on its own sidecar, everyone else on the shared one, which
/// never holds a login. Memory is budgeted in the app, not by a container cap.
/// </summary>
public class SidecarPoolTests
{
    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid();

    private static (SidecarPool pool, string root) NewPool()
    {
        string root = Path.Combine(Path.GetTempPath(), "rz-pool-" + Guid.NewGuid().ToString("N"));
        var folder = new WorkingFolderStructure(Options.Create(new Paths { BridgeFolder = root, TempFolder = Path.Combine(root, "tmp") }));
        return (new SidecarPool(folder, NullLogger.Instance), root);
    }

    [Fact]
    public async Task Only_accounts_with_logins_get_their_own_instance()
    {
        var (pool, root) = NewPool();
        try
        {
            pool.SetUsersWithLogins([Alice]);
            Assert.Same(pool.Default, pool.For(Bob));
            Assert.Same(pool.Default, pool.For(Guid.Empty));
            SidecarProcessManager alice = pool.For(Alice);
            Assert.NotSame(pool.Default, alice);
            Assert.Same(alice, pool.For(Alice));
            Assert.Equal(Alice, alice.InstanceKey);
            Assert.NotEqual(pool.Default.Port, alice.Port);

            pool.AddUserWithLogins(Bob);
            Assert.NotSame(alice, pool.For(Bob));

            // Last login removed: back to the shared instance.
            pool.SetUsersWithLogins([Bob]);
            Assert.Same(pool.Default, pool.For(Alice));
        }
        finally
        {
            await pool.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Calls_run_as_the_scoped_account_and_nesting_restores()
    {
        var (pool, root) = NewPool();
        try
        {
            pool.SetUsersWithLogins([Alice]);
            Assert.Same(pool.Default, pool.Current);
            using (SidecarScope.Enter(Alice))
            {
                Assert.Same(pool.For(Alice), pool.Current);
                using (SidecarScope.Enter(Guid.Empty))
                    Assert.Same(pool.Default, pool.Current);
                Assert.Equal(Alice, SidecarScope.Current);
            }
            Assert.Equal(Guid.Empty, SidecarScope.Current);
        }
        finally
        {
            await pool.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Login_cookies_never_go_into_the_shared_instance()
    {
        var (pool, root) = NewPool();
        try
        {
            var jar = new CookieJarBridge(NullLogger<CookieJarBridge>.Instance, pool);
            // Bob has no logins: refused before any JVM is started or touched.
            Assert.Equal(0, jar.Inject(Bob, [new HarvestedCookie("sid", "x", "example.org")]));
            Assert.Empty(jar.Snapshot(Bob, "example.org"));
            Assert.False(pool.Default.IsReady);
        }
        finally
        {
            await pool.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    [Theory]
    // cost, running, totalMb, availableMb, percent, reserve, max -> verdict
    [InlineData(2500, 8, 65536, 30000, 40, 2048, 8, V.AtCap)]
    [InlineData(2500, 0, 0, 0, 40, 2048, 8, V.Fits)]            // host memory unreadable: count cap only
    [InlineData(2500, 10, 65536, 30000, 40, 2048, 20, V.OverBudget)] // 11 x 2.5 GB > 40% of 64 GB
    [InlineData(2500, 1, 65536, 4000, 40, 2048, 8, V.HostLow)]  // budget fine, host busy right now
    [InlineData(2500, 1, 65536, 30000, 40, 2048, 8, V.Fits)]
    public void Memory_budget(long cost, int running, long total, long available, int percent, int reserve, int max, V expected) =>
        Assert.Equal(expected, MemoryBudget.Decide(cost, running, total, available, percent, reserve, max));

    [Fact]
    public void Account_instance_copies_extension_settings_but_keeps_its_own_sign_in()
    {
        string root = Path.Combine(Path.GetTempPath(), "rz-seed-" + Guid.NewGuid().ToString("N"));
        string shared = Path.Combine(root, "sidecar"), mine = Path.Combine(root, "mine");
        Directory.CreateDirectory(Path.Combine(shared, "settings"));
        Directory.CreateDirectory(Path.Combine(mine, "settings"));
        try
        {
            Save(Path.Combine(shared, "settings", "source_1.xml"), new() { ["mirror"] = "new.example", ["auth_token"] = "owners" });
            Save(Path.Combine(mine, "settings", "source_1.xml"), new() { ["mirror"] = "old.example", ["auth_token"] = "mine" });
            File.WriteAllText(Path.Combine(shared, "settings", "cookie_store.xml"), "<map/>");

            SidecarInstanceSeed.Run(shared, mine, NullLogger.Instance);

            Dictionary<string, string> got = XDocument.Load(Path.Combine(mine, "settings", "source_1.xml")).Root!
                .Elements("entry").ToDictionary(e => e.Attribute("key")!.Value, e => e.Value);
            Assert.Equal("new.example", got["mirror"]);
            Assert.Equal("mine", got["auth_token"]);
            Assert.False(File.Exists(Path.Combine(mine, "settings", "cookie_store.xml")));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Save(string file, Dictionary<string, string> values) =>
        new XDocument(
            new XDocumentType("properties", null, "http://java.sun.com/dtd/properties.dtd", null),
            new XElement("properties",
                values.Select(kv => new XElement("entry", new XAttribute("key", kv.Key), kv.Value)))).Save(file);
}
