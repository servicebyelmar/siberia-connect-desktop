using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using SiberiaConnect;

// Isolated integration test; the launcher builds only a throwaway copy of the
// client with localhost diagnostics. Nothing in this process needs an account.
internal static class LoopbackSmoke
{
    private static readonly string Root = AppContext.BaseDirectory;
    private static readonly string Engine = Path.Combine(Root, "core", "xray.exe");
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void Check(bool ok, string description)
    {
        if (!ok) throw new Exception("FAIL: " + description);
        Console.WriteLine("PASS loopback: " + description);
    }

    private static Process Child(VpnCore core) =>
        (Process)typeof(VpnCore).GetField("_proc", Private)!.GetValue(core);

    private static void Health(VpnCore core) =>
        typeof(VpnCore).GetMethod("HealthTick", Private, null, new[] { typeof(bool) }, null)!
            .Invoke(core, new object[] { true });

    private static void WaitFor(Func<bool> ready, string step)
    {
        var deadline = Environment.TickCount64 + 20_000;
        while (!ready())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException(step);
            Thread.Sleep(100);
        }
    }

    public static int Main()
    {
        try { Run(); return 0; }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }

    private static void Run()
    {
        if (Environment.GetCommandLineArgs().Length != 1) throw new Exception("No arguments allowed");
        var probe = typeof(VpnCore).GetField("ProbeUrl", BindingFlags.NonPublic | BindingFlags.Static);
        if ((string)probe!.GetRawConstantValue() != "http://127.0.0.1:1/probe")
            throw new Exception("Not the isolated fixture build");
        var data = Path.Combine(Root, "data-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("SC_INSTANCE", "ci-loopback");
        Environment.SetEnvironmentVariable("SC_DATA_ROOT", data);
        Environment.SetEnvironmentVariable("SC_API_BASE", "http://127.0.0.1:1/app/api/v1/");
        Environment.SetEnvironmentVariable("SC_UPDATE_BASE", "http://127.0.0.1:1/");
        var id = Guid.NewGuid();
        using var fixture = new Fixture(id);
        VpnCore core = null;
        try
        {
            core = new VpnCore();
            core.State.AutoSelect = false;
            core.State.TunMode = true;
            if (!string.IsNullOrEmpty(core.State.AuthToken) || core.HasSub ||
                !Directory.Exists(Path.Combine(data, "SiberiaConnect.ci-loopback")))
                throw new Exception("Unexpected profile");
            string endpoint = $"vless://{id}@127.0.0.1:{fixture.Port}?type=tcp&security=none";
            core.State.Servers.Add(new ServerItem { Guid = "first", Uri = endpoint + "#one", Name = "A" });
            core.State.Servers.Add(new ServerItem { Guid = "second", Uri = endpoint + "#two", Name = "B" });
            core.State.Selected = "first";
            var states = new System.Collections.Concurrent.ConcurrentQueue<string>();
            core.Changed += ev => states.Enqueue(ev["state"]?.ToString() ?? "");
            core.Connect();
            Check(!core.Running && !core.TunActive && Child(core) == null && fixture.Pings == 0 && states.Contains("error"),
                "SC_INSTANCE rejects TUN before any engine start");
            core.State.TunMode = false;
            // A failed UI notification must not leave the button busy, the health
            // timer active, or the client running after its child was stopped.
            foreach (var phase in new[] { "connecting", "on" })
            {
                void FailNotification(System.Text.Json.Nodes.JsonObject ev)
                {
                    if (ev["state"]?.ToString() == phase) throw new InvalidOperationException("fixture");
                }
                core.Changed += FailNotification;
                try { core.Connect(); }
                finally { core.Changed -= FailNotification; }
                Check(!core.Running && !core.Busy && !core.TunActive && core.Since == 0 &&
                    !core.State.ProxySaved && Child(core) == null && states.Last() == "error" &&
                    typeof(VpnCore).GetField("_health", Private)!.GetValue(core) == null,
                    "failure at " + phase + " cleared pending and running state");
            }
            core.Connect();
            Check(core.Running && core.ActiveGuid == "first" && fixture.Pings > 0 && !core.State.ProxySaved,
                "client and local peer returned 204 without a system proxy");
            Health(core);
            WaitFor(() => fixture.Bulk > 0, "bulk response");
            Check((int)typeof(VpnCore).GetField("_bulkFails", Private)!.GetValue(core) == 0 && core.Running,
                "health check read >=120000 bytes from a 128 KiB fixture");
            int first = Child(core).Id, pings = fixture.Pings;
            core.Select("second");
            Check(core.Running && core.ActiveGuid == "second" && Child(core).Id != first && fixture.Pings > pings,
                "switching synthetic selection reconnected");
            int selected = Child(core).Id;
            core.Select("second");
            Check(core.Running && Child(core).Id == selected, "selecting the same item did not restart");
            fixture.FailOnce();
            pings = fixture.Pings;
            Health(core);
            Check(core.Running && Child(core).Id != selected && fixture.Pings >= pings + 2,
                "one injected 503 triggered recovery, next request passed");
            var child = Child(core);
            int before = child.Id;
            if (!string.Equals(child.StartInfo.FileName, Engine, StringComparison.OrdinalIgnoreCase))
                throw new Exception("Refusing to stop another process");
            pings = fixture.Pings;
            child.Kill();  // only the child this test just started
            WaitFor(() => core.Running && !core.Busy && !ReferenceEquals(Child(core), child) &&
                Child(core) is { HasExited: false } restarted &&
                restarted.Id != before && fixture.Pings > pings, "core exit recovery");
            Check(core.ActiveGuid == "second", "unexpected child exit recovered on the selected item");
            int prior = (int)typeof(VpnCore).GetField("_userGen", Private)!.GetValue(core);
            core.Kick("fixture", 600);
            core.UserDisconnect();
            pings = fixture.Pings;
            core.Connect(prior);
            Thread.Sleep(1100);
            Check(!core.Running && Child(core) == null && fixture.Pings == pings,
                "manual disconnect cancelled stale recovery");
            core.Connect();
            Check(core.Running && fixture.Pings > pings, "explicit reconnect succeeded");
            core.UserDisconnect();
            Check(!core.Running && !core.TunActive && Child(core) == null && !core.State.ProxySaved,
                "shutdown has no client child or proxy ownership");
        }
        finally
        {
            core?.Shutdown();
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private int failNext, pings, bulk;
        public int Pings => Volatile.Read(ref pings);
        public int Bulk => Volatile.Read(ref bulk);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public void FailOnce() => Interlocked.Exchange(ref failNext, 1);

        private readonly byte[] expected;

        public Fixture(Guid id)
        {
            // Fixed response fixture, not a forwarder. Accept only the current
            // synthetic client's single expected VLESS/TCP frame to 127.0.0.1:1.
            expected = new byte[] { 0 }.Concat(id.ToByteArray(bigEndian: true))
                .Concat(new byte[] { 0, 1, 0, 1, 1, 127, 0, 0, 1 }).ToArray();
            listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient c;
                    try { c = await listener.AcceptTcpClientAsync(); }
                    catch { break; }
                    _ = Task.Run(() => Serve(c));
                }
            });
        }

        private void Serve(TcpClient client)
        {
            using (client)
            {
                client.ReceiveTimeout = client.SendTimeout = 3000;
                try
                {
                    var stream = client.GetStream();
                    var header = new byte[expected.Length];
                    stream.ReadExactly(header);
                    if (!header.AsSpan().SequenceEqual(expected)) return;
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    string request = reader.ReadLine() ?? "";
                    for (int i = 0; i < 50 && !string.IsNullOrEmpty(reader.ReadLine()); i++) { }
                    var payload = Array.Empty<byte>();
                    var status = "404 Not Found";
                    if (request.StartsWith("GET /probe "))
                    {
                        Interlocked.Increment(ref pings);
                        status = Interlocked.Exchange(ref failNext, 0) == 1 ? "503 Unavailable" : "204 No Content";
                    }
                    if (request.StartsWith("GET /bulk "))
                    {
                        payload = new byte[131072];
                        status = "200 OK";
                    }
                    stream.Write(new byte[] { 0, 0 }); // synthetic response header
                    stream.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: {payload.Length}\r\n\r\n"));
                    if (payload.Length > 0)
                    {
                        stream.Write(payload);
                        Interlocked.Increment(ref bulk);
                    }
                }
                catch (IOException) { }
            }
        }
        public void Dispose() => listener.Stop();
    }
}
