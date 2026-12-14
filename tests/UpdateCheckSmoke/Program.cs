using System.Text.Json.Nodes;
using SiberiaConnect;

// No UI runtime, network, installer or real profile. Hold the timer request at a
// deterministic await point and drive the same coordinator used by MainForm.
var check = new UpdateCheck();
var events = new List<JsonObject>();
int passed = 0;

void Require(bool ok, string name)
{
    if (!ok) throw new Exception("FAIL " + name);
}

async Task Scenario(string name, bool manualFirst, bool manualJoin, string version, string error,
    string expected, Exception fault = null)
{
    events.Clear();
    int calls = 0;
    var pending = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<(string, string)> Query() { calls++; return pending.Task; }
    var first = check.RunAsync(manualFirst, Query, events.Add);
    var second = check.RunAsync(manualJoin, Query, events.Add);
    var third = check.RunAsync(manualJoin, Query, events.Add);
    Require(calls == 1 && events.Count == 0, name + " single query");
    Require(!await second && !await third, name + " no duplicate download");
    if (fault == null) pending.SetResult((version, error));
    else pending.SetException(fault);
    try
    {
        var available = await first.WaitAsync(TimeSpan.FromSeconds(2));
        Require(fault == null && available == (version != null), name + " one owner");
    }
    catch (Exception ex) when (ReferenceEquals(ex, fault)) { }

    Require(events.Count == (expected == null ? 0 : 1), name + " terminal count");
    if (expected != null)
    {
        var ev = events.Single();
        Require((string)ev["type"] == "update" && (string)ev["stage"] == expected, name + " stage");
        if (error != null) Require((string)ev["text"] == error, name + " reason");
        if (version != null) Require((string)ev["version"] == version, name + " version");
        if (fault != null) Require(!string.IsNullOrEmpty((string)ev["text"]) &&
            (string)ev["text"] != fault.Message, name + " safe error");
    }
    Console.WriteLine("PASS " + name);
    passed++;
}

await Scenario("timer then manual: current", false, true, null, null, "none");
await Scenario("timer then manual: offline", false, true, null, "Нет связи", "error");
await Scenario("timer then manual: available", false, true, "99.0.1", null, "available");
await Scenario("timer then manual: timeout", false, true, null, null, "error", new TimeoutException());
await Scenario("timer then manual: cancellation", false, true, null, null, "error", new OperationCanceledException());
await Scenario("timer then manual: unexpected fault", false, true, null, null, "error", new IOException("test-detail"));
await Scenario("retry after fault", true, false, null, null, "none");
await Scenario("manual then timer: available", true, false, "99.0.2", null, "available");
await Scenario("timer alone: current", false, false, null, null, null);
await Scenario("timer alone: offline", false, false, null, "Нет связи", null);
await Scenario("timer alone: fault", false, false, null, null, null, new IOException());
await Scenario("timer alone: available", false, false, "99.0.3", null, "available");
Console.WriteLine($"PASS {passed} update-check scenarios");
