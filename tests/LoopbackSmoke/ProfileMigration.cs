using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SiberiaConnect;

// Separate test executable. No MainForm, core, registry, scheduler, real account or installer.
internal static class ProfileMigration
{
    private static void Require(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException("Migration fixture: " + step);
    }

    private static AppState Sample(bool changed) => new()
    {
        SubUrl = "https://profile.example.invalid/sub/fixture",
        Servers = new()
        {
            new() { Guid = "fi", Name = "Ледокол", Uri = "https://fi.example.invalid" },
            new() { Guid = "kz", Name = "🇰🇿 Ирбис · Южный", Uri = "https://kz.example.invalid" }
        },
        Selected = changed ? "fi" : "kz",
        LastUpdate = new DateTime(2026, 12, 9, 3, 33, 8, DateTimeKind.Utc),
        AutoStart = true, TunMode = true, Backdrop = "acrylic", AutoSelect = false, AutoUpdate = changed,
        NetNodes = new() { new() { Key = "wifi-test", Guid = "kz", Name = "🇰🇿 Ирбис · Южный" } },
        DeviceId = "synthetic-pc", InstallSecret = "synthetic-install", AuthToken = "synthetic-login",
        AutoRegDone = true, TokenFromInstall = true, LoginCode = "synthetic-code", DeadToken = "synthetic-old",
        ProxySaved = true, PrevProxyEnable = 1, PrevProxyServer = "proxy.example.invalid:1234",
        PrevProxyOverride = "localhost", OurProxy = "127.0.0.1:12345"
    };

    private static void Compare(AppState state, bool changed)
    {
        Require(JsonSerializer.Serialize(state) == JsonSerializer.Serialize(Sample(changed)), "profile mismatch");
    }

    private static void VerifyEncrypted(string directory, bool changed)
    {
        var main = File.ReadAllBytes(Path.Combine(directory, "state.dat"));
        var backup = File.ReadAllBytes(Path.Combine(directory, "state.bak"));
        Require(main.AsSpan().SequenceEqual(backup), "backup mismatch");
        Require(!File.Exists(Path.Combine(directory, "state.json")), "unexpected plain text");
        var json = ProtectedData.Unprotect(main, Encoding.UTF8.GetBytes("SiberiaConnect.state.v1"),
            DataProtectionScope.CurrentUser);
        Compare(JsonSerializer.Deserialize<AppState>(json), changed);
        CryptographicOperations.ZeroMemory(json);
        var rejected = false;
        try { ProtectedData.Unprotect(main, Encoding.UTF8.GetBytes("synthetic-wrong"), DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { rejected = true; }
        Require(rejected, "wrong entropy was accepted");
    }

    public static void Main(string[] args)
    {
        Require(OperatingSystem.IsWindows() && args.Length == 1, "Windows fixture only");
        var phase = args[0];
        var old = phase is "seed" or "rollback" or "read-back";
        var version = typeof(AppState).Assembly.GetName().Version!.ToString(3);
        Require(version == (old ? "1.10.1" : "1.10.2"), "wrong assembly");
        const string instance = "ci-restore";
        var root = Environment.GetEnvironmentVariable("SC_DATA_ROOT");
        Require(Environment.GetEnvironmentVariable("SC_INSTANCE") == instance &&
            !string.IsNullOrEmpty(root) && string.Equals(Path.GetFullPath(root),
                Path.GetFullPath(Path.Combine(Path.GetTempPath(), "profile")), StringComparison.OrdinalIgnoreCase),
            "isolated profile required");
        var directory = Path.Combine(root, "SiberiaConnect." + instance);
        var main = Path.Combine(directory, "state.dat");
        switch (phase)
        {
            case "seed":
                Require(!Directory.Exists(directory), "not an empty fixture");
                Sample(false).Save();
                VerifyEncrypted(directory, false);
                Compare(AppState.Load(), false);
                break;
            case "upgrade":
                Compare(AppState.Load(), false);
                VerifyEncrypted(directory, false);
                var next = AppState.Load();
                next.Selected = "fi";
                next.AutoUpdate = true;
                next.Save();
                VerifyEncrypted(directory, true);
                break;
            case "rollback":
            case "read-back":
                Compare(AppState.Load(), true);
                VerifyEncrypted(directory, true);
                break;
            case "recover":
                VerifyEncrypted(directory, true);
                File.WriteAllBytes(main, new byte[] { 1, 2, 3 });
                Compare(AppState.Load(), true);
                VerifyEncrypted(directory, true);
                File.Delete(main);
                Compare(AppState.Load(), true);
                VerifyEncrypted(directory, true);
                break;
            default:
                throw new InvalidOperationException("Unknown test phase");
        }
        Console.WriteLine($"PASS migration: {version} {phase} (DPAPI CurrentUser, complete profile and backup)");
    }
}
