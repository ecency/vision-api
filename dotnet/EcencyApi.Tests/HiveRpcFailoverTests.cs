using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using EcencyApi.Infrastructure;
using Xunit;

namespace EcencyApi.Tests;

/// <summary>
/// Exercises the dhive-style node failover in HiveRpcClient against local stub
/// HTTP servers: rate-limit / overload / timeout on one node must transparently
/// roll over to the next healthy node, and a healthy node becomes sticky.
/// </summary>
public class HiveRpcFailoverTests
{
    /// <summary>Minimal loopback HTTP server returning a scripted response per request.</summary>
    private sealed class StubNode : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Func<string, int> _handler; // returns HTTP status; 200 => valid RPC result
        public string Url { get; }
        public int Hits;

        /// <summary>Whether this node serves account metadata. Nodes that strip it
        /// answer with a well-formed account whose posting_json_metadata is empty.</summary>
        public bool ServesMetadata = true;

        /// <summary>The JSON-RPC error a -7 answers with, and its HTTP status.</summary>
        public (int Code, string Message) RpcError = (-32603, "Internal Error");
        public int RpcErrorStatus = 200;

        /// <summary>A node that does not have the account yet: get_accounts is [].</summary>
        public bool KnowsTheAccount = true;

        /// <summary>Headers added to every response.</summary>
        public Dictionary<string, string> Headers = new();

        // A healthy node's get_accounts result. Account-metadata presence matters:
        // GetAccounts prefers a node that serves it, so the default stub carries it.
        private string AccountResultBody =>
            !KnowsTheAccount ? """{"jsonrpc":"2.0","id":1,"result":[]}""" :
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":[{\"name\":\"served-by\",\"port\":\"" + Url
            + "\",\"posting_json_metadata\":" + (ServesMetadata ? "\"{\\\"profile\\\":{}}\"" : "\"\"") + "}]}";

        public StubNode(Func<int> handler) : this(_ => handler())
        {
        }

        /// <param name="handler">Given the qualified method of the request, returns
        /// the scripted status. Lets one node answer point reads quickly and feed
        /// queries slowly, which is the shape the call-class split exists for.</param>
        public StubNode(Func<string, int> handler)
        {
            _handler = handler;
            var port = GetFreePort();
            Url = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = Loop();
        }

        private async Task Loop()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { return; }

                Interlocked.Increment(ref Hits);
                string requestBody;
                using (var reader = new StreamReader(ctx.Request.InputStream))
                {
                    requestBody = await reader.ReadToEndAsync();
                }
                var method = MethodOf(requestBody);
                var status = _handler(method);
                byte[] body;
                if (status == 200)
                {
                    body = Encoding.UTF8.GetBytes(
                        AccountResultBody);
                }
                else if (status == -1)
                {
                    // Simulate a hang/timeout: delay past the client timeout, then close.
                    await Task.Delay(3000);
                    body = Encoding.UTF8.GetBytes("{}");
                    status = 200;
                }
                else if (status == -2)
                {
                    // Slow but successful: answers correctly after 1.5s (above the
                    // 1s unproven prior, below any test timeout).
                    await Task.Delay(1500);
                    body = Encoding.UTF8.GetBytes(
                        AccountResultBody);
                    status = 200;
                }
                else if (status == -3)
                {
                    // Malformed 200: valid JSON, no error field, no usable result —
                    // the shape observed from misbehaving production nodes.
                    body = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1}");
                    status = 200;
                }
                else if (status == -4)
                {
                    // RPC-level error: the node answered, the error is the
                    // application's (no failover, no health penalty).
                    body = Encoding.UTF8.GetBytes(
                        "{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"message\":\"boom\"}}");
                    status = 200;
                }
                else if (status == -5)
                {
                    // Well-formed array whose entries are scalars: passes a bare
                    // "is an array" check but carries no readable account.
                    body = Encoding.UTF8.GetBytes(
                        "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":[\"invalid\"]}");
                    status = 200;
                }
                else if (status == -6)
                {
                    // hivemind without the method asked for.
                    var bare = method[(method.LastIndexOf('.') + 1)..];
                    body = Encoding.UTF8.GetBytes(
                        "{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32602,\"message\":\"Assert Exception:unknown method: bridge_api"
                        + bare + "\"}}");
                    status = 200;
                }
                else if (status == -7)
                {
                    body = Encoding.UTF8.GetBytes(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = 1,
                        ["error"] = new JsonObject { ["code"] = RpcError.Code, ["message"] = RpcError.Message },
                    }.ToJsonString());
                    status = RpcErrorStatus;
                }
                else
                {
                    body = Encoding.UTF8.GetBytes("rate limited");
                }

                foreach (var (k, v) in Headers) ctx.Response.Headers[k] = v;
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = body.Length;
                try
                {
                    await ctx.Response.OutputStream.WriteAsync(body);
                    ctx.Response.Close();
                }
                catch { /* client may have moved on */ }
            }
        }

        /// <summary>The qualified method of a JSON-RPC request, in either the
        /// dotted form or the legacy `call` envelope.</summary>
        private static string MethodOf(string body)
        {
            try
            {
                var req = JsonNode.Parse(body);
                var method = req?["method"]?.GetValue<string>() ?? "";
                return method == "call"
                    ? (req?["params"]?[0]?.GetValue<string>() ?? "") + "." +
                      (req?["params"]?[1]?.GetValue<string>() ?? "")
                    : method;
            }
            catch
            {
                return "";
            }
        }

        private static int GetFreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            _listener.Close();
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task RateLimitedNode_FailsOverToHealthyNode()
    {
        await using var bad = new StubNode(() => 429);   // always rate-limited
        await using var good = new StubNode(() => 200);  // healthy

        var client = new HiveRpcClient(new[] { bad.Url, good.Url }, timeoutMs: 1500);

        var result = await client.Call("condenser_api", "get_accounts", new JsonArray());

        Assert.NotNull(result);
        Assert.Equal("served-by", result![0]!["name"]!.GetValue<string>());
        // A 429 must advance immediately — exactly one hit on the bad node, no wasted retry.
        Assert.Equal(1, bad.Hits);
        Assert.True(good.Hits >= 1);
    }

    [Fact]
    public async Task HealthyNode_BecomesSticky()
    {
        await using var bad = new StubNode(() => 503);
        await using var good = new StubNode(() => 200);

        var client = new HiveRpcClient(new[] { bad.Url, good.Url }, timeoutMs: 1500);

        await client.Call("condenser_api", "get_dynamic_global_properties", new JsonArray());
        var badAfterFirst = bad.Hits;

        // Second call should go straight to the now-sticky healthy node.
        await client.Call("condenser_api", "get_dynamic_global_properties", new JsonArray());

        Assert.Equal(badAfterFirst, bad.Hits); // bad node not touched again
        Assert.True(good.Hits >= 2);
    }

    [Fact]
    public async Task TimeoutNode_FailsOverToHealthyNode()
    {
        await using var slow = new StubNode(() => -1);   // hangs past the timeout
        await using var good = new StubNode(() => 200);

        var client = new HiveRpcClient(new[] { slow.Url, good.Url }, timeoutMs: 800, failoverThreshold: 1);

        var result = await client.Call("condenser_api", "get_accounts", new JsonArray());

        Assert.NotNull(result);
        Assert.Equal("served-by", result![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task DeadNode_IsParkedAfterThreeTimeouts_AndSkippedWhileOthersServe()
    {
        // A node that never answers used to keep its "unexplored" standing
        // (timeouts below the slow-failure floor left no latency sample, and a
        // failure only demoted it for 30s), so it was retried every window and
        // took whole bursts of concurrent calls. Now: a timeout is a latency
        // sample, three failures in a row park it, and a parked node is skipped
        // while any other node is available.
        await using var dead = new StubNode(() => -1);      // hangs past the timeout
        var flakyStatus = 200;
        await using var flaky = new StubNode(() => flakyStatus);
        var goodStatus = 200;
        await using var good = new StubNode(() => goodStatus);

        long now = 0;
        var client = new HiveRpcClient(new[] { dead.Url, flaky.Url, good.Url }, timeoutMs: 300, failoverThreshold: 1, clock: () => now);

        // Three calls, each past the previous one's 30s recent-failure window:
        // the dead node (config order, all unproven) is tried first every time.
        for (var i = 0; i < 3; i++)
        {
            if (i > 0) now += 31_000;
            await client.Call("condenser_api", "get_accounts", new JsonArray());
        }
        // The stub's accept loop is single-threaded and its hang outlives the
        // client timeout, so later attempts queue in the listener backlog and
        // never reach its hit counter; the client's own per-node counters are
        // the measure of what was attempted.
        var view = client.HealthSnapshot()[0]!;
        Assert.Equal(3, view["calls"]!.GetValue<long>());
        Assert.Equal(3, view["timeouts"]!.GetValue<long>());
        Assert.Equal(3, view["samples"]!.GetValue<int>());       // the timeouts ARE latency samples
        // ...floored at the unproven prior: a 300ms timeout must not make a
        // node that never answered look faster than nodes never tried.
        Assert.True(view["ewma_ms"]!.GetValue<double>() > 1000);
        Assert.True(view["parked_for_ms"]!.GetValue<long>() > 0); // parked after the third

        // The leader hiccups: with the dead node parked, the call skips it and
        // fails over from flaky straight to good instead of handing the dead
        // node the burst.
        flakyStatus = 500;
        await client.Call("condenser_api", "get_accounts", new JsonArray());
        flakyStatus = 200;
        Assert.Equal(3, client.HealthSnapshot()[0]!["calls"]!.GetValue<long>());
        Assert.True(good.Hits >= 1);

        // The park lapses (30s). Its timeouts were recorded as latency (floored
        // above the unproven prior), so the dead node now ranks behind the
        // proven leader AND behind the never-tried node: a leader hiccup goes
        // to the untried node, not to it.
        now += 31_000;
        flakyStatus = 500;
        await client.Call("condenser_api", "get_accounts", new JsonArray());
        Assert.Equal(3, client.HealthSnapshot()[0]!["calls"]!.GetValue<long>());

        // Only when every other node fails is it probed: one attempt, which
        // fails and re-parks it for twice as long.
        flakyStatus = 500;
        goodStatus = 500;
        await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));
        flakyStatus = 200;
        goodStatus = 200;
        view = client.HealthSnapshot()[0]!;
        Assert.Equal(4, view["calls"]!.GetValue<long>());
        Assert.True(view["parked_for_ms"]!.GetValue<long>() > 30_000);

        // Inside the doubled park no probe is made, even past the recent-failure window.
        now += 45_000;
        await client.Call("condenser_api", "get_accounts", new JsonArray());
        Assert.Equal(4, client.HealthSnapshot()[0]!["calls"]!.GetValue<long>());
    }

    [Fact]
    public async Task ParkingEndsTheSameNodeRetry_WithTheDefaultFailoverThreshold()
    {
        // failoverThreshold 2 (the default client) retries a node once before
        // moving on. The failure that parks the node must end that retry too,
        // or the parked node gets one more attempt, one more timeout, and a
        // park that starts out twice as long.
        await using var dead = new StubNode(() => -1);
        await using var good = new StubNode(() => 200);
        long now = 0;
        var client = new HiveRpcClient(new[] { dead.Url, good.Url }, timeoutMs: 200, failoverThreshold: 2, clock: () => now);

        await client.Call("condenser_api", "get_accounts", new JsonArray()); // dead: 2 attempts, then good
        var view = client.HealthSnapshot()[0]!;
        Assert.Equal(2, view["calls"]!.GetValue<long>());
        Assert.Equal(0, view["parked_for_ms"]!.GetValue<long>());

        now += 31_000;
        await client.Call("condenser_api", "get_accounts", new JsonArray()); // third failure parks: ONE attempt
        view = client.HealthSnapshot()[0]!;
        Assert.Equal(3, view["calls"]!.GetValue<long>());
        Assert.Equal(30_000, view["parked_for_ms"]!.GetValue<long>());
    }

    [Fact]
    public async Task AllNodesFailureParked_AreStillTried()
    {
        // A pool that is entirely parked degrades to "try them", never to
        // "try nothing": the caller gets the node error, not a synthetic one.
        await using var dead = new StubNode(() => -1);
        long now = 0;
        var client = new HiveRpcClient(new[] { dead.Url }, timeoutMs: 200, failoverThreshold: 1, clock: () => now);
        for (var i = 0; i < 3; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));
        }
        Assert.Equal(3, client.HealthSnapshot()[0]!["calls"]!.GetValue<long>());
        Assert.True(client.HealthSnapshot()[0]!["parked_for_ms"]!.GetValue<long>() > 0);
        await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));
        Assert.Equal(4, client.HealthSnapshot()[0]!["calls"]!.GetValue<long>());
    }

    [Fact]
    public async Task ANodeOutOfItsPark_AdmitsOneProbeAtATime()
    {
        // Calls in flight when a park lapses all still hold the node in the
        // ordering they took at their start. It ranks last, so they reach it
        // only when every other node has failed them; when that happens to a
        // whole burst at once, only ONE call may probe the recovering node. The
        // rest fail fast instead of each paying the timeout against a node that
        // was not answering a moment ago. This is the burst the parking exists
        // to prevent, seen from the other side of the park.
        await using var dead = new StubNode(() => -1);
        var flakyStatus = 200;
        await using var flaky = new StubNode(() => flakyStatus);
        var goodStatus = 200;
        await using var good = new StubNode(() => goodStatus);
        long now = 0;
        var client = new HiveRpcClient(new[] { dead.Url, flaky.Url, good.Url }, timeoutMs: 300, failoverThreshold: 1, clock: () => now);

        for (var i = 0; i < 3; i++)
        {
            if (i > 0) now += 31_000;
            await client.Call("condenser_api", "get_accounts", new JsonArray());
        }
        Assert.True(client.HealthSnapshot()[0]!["parked_for_ms"]!.GetValue<long>() > 0);
        now += 31_000; // the park lapses: half-open

        // The leaders throttle (429): responsive, failing every call, and never
        // failure-parked by it, so the pool is not "entirely down" and the
        // half-open rule is what decides who reaches the recovering node.
        flakyStatus = 429;
        goodStatus = 429;
        var burst = Enumerable.Range(0, 12)
            .Select(async _ =>
            {
                try { await client.Call("condenser_api", "get_accounts", new JsonArray()); return true; }
                catch { return false; }
            })
            .ToArray();
        var served = await Task.WhenAll(burst);
        flakyStatus = 200;
        goodStatus = 200;
        Assert.All(served, ok => Assert.False(ok)); // nothing answered: the dead node is dead
        var view = client.HealthSnapshot()[0]!;
        Assert.Equal(4, view["calls"]!.GetValue<long>());               // exactly one probe out of twelve
        Assert.True(view["parked_for_ms"]!.GetValue<long>() > 30_000);  // which re-parked it for longer

        // With the leaders back, the re-parked node is skipped.
        await client.Call("condenser_api", "get_accounts", new JsonArray());
        Assert.Equal(4, client.HealthSnapshot()[0]!["calls"]!.GetValue<long>());
    }

    [Fact]
    public async Task AHealthyNodeWithOverlappingTimeouts_IsNotParked()
    {
        // Production shape: the node that answers ~98% of calls has three
        // heavy queries time out at once. Three "consecutive" failures, yet it
        // is answering everything else; parking it would push the load onto
        // weaker nodes. Only a node that is not answering gets parked.
        var hang = false;
        await using var busy = new StubNode(() => hang ? -1 : 200);
        await using var spare = new StubNode(() => 200);
        long now = 0;
        var client = new HiveRpcClient(new[] { busy.Url, spare.Url }, timeoutMs: 200, failoverThreshold: 1, clock: () => now);

        for (var i = 0; i < 40; i++)
        {
            await client.Call("condenser_api", "get_accounts", new JsonArray());
        }
        // Three overlapping timeouts: the calls start together, each holding an
        // ordering with the busy node first, and all three fail on it at the
        // same time before failing over to the spare.
        hang = true;
        await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => client.Call("condenser_api", "get_accounts", new JsonArray())));
        hang = false;
        var view = client.HealthSnapshot()[0]!;
        Assert.Equal(3, view["consecutive_failures"]!.GetValue<int>());
        Assert.Equal(0, view["parked_for_ms"]!.GetValue<long>());
        Assert.True(view["failure_rate"]!.GetValue<double>() < 0.5);

        // With an alternative available the ranking stops trying it, so its
        // fraction can only climb where it keeps being tried: a node that is the
        // only option and keeps failing crosses the fraction and is parked.
        var dying = false;
        await using var only = new StubNode(() => dying ? -1 : 200);
        var lone = new HiveRpcClient(new[] { only.Url }, timeoutMs: 200, failoverThreshold: 1, clock: () => now);
        for (var i = 0; i < 10; i++)
        {
            await lone.Call("condenser_api", "get_accounts", new JsonArray());
        }
        dying = true;
        for (var i = 0; i < 8; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => lone.Call("condenser_api", "get_accounts", new JsonArray()));
        }
        view = lone.HealthSnapshot()[0]!;
        Assert.True(view["failure_rate"]!.GetValue<double>() >= 0.5);
        Assert.True(view["parked_for_ms"]!.GetValue<long>() > 0);
    }

    [Fact]
    public async Task RateLimits_DoNotCountTowardFailureParking()
    {
        // 429s have their own parking and a throttled node is responsive: two
        // 429s and one hard failure must not hard-park it.
        var status = 429;
        await using var throttled = new StubNode(() => status);
        await using var good = new StubNode(() => 200);
        long now = 0;
        var client = new HiveRpcClient(new[] { throttled.Url, good.Url }, timeoutMs: 500, failoverThreshold: 1, clock: () => now);

        await client.Call("condenser_api", "get_accounts", new JsonArray()); // 429 -> rate-limit parked
        now += 61_000;                                                         // that park lapses
        await client.Call("condenser_api", "get_accounts", new JsonArray()); // 429 again
        now += 61_000;
        status = 500;
        await client.Call("condenser_api", "get_accounts", new JsonArray()); // one hard failure
        var view = client.HealthSnapshot()[0]!;
        Assert.Equal(3, view["calls"]!.GetValue<long>());
        Assert.Equal(2, view["rate_limited"]!.GetValue<long>());
        Assert.Equal(0, view["parked_for_ms"]!.GetValue<long>());
    }

    [Fact]
    public void TheNodeTrace_HoldsAMinuteBackLongerThanThePoolsTimeout()
    {
        var client = new HiveRpcClient(new[] { "https://a.example" }, timeoutMs: 30_000, failoverThreshold: 1,
            clock: null, traceLog: _ => { });
        Assert.Equal(35_000, client.Trace.GraceMs); // the timeout, plus scheduling slack
    }

    [Fact]
    public async Task TheNodeTrace_RecordsEveryUpstreamRequest_WithoutChangingRouting()
    {
        // The throttled node is still tried first and the call still lands on
        // the good node; the trace saw one 429 on one and one answer on the
        // other, in the second they were sent.
        await using var throttled = new StubNode(() => 429);
        await using var good = new StubNode(() => 200);
        long unixMs = 1_700_000_040_000;
        var lines = new List<string>();
        var client = new HiveRpcClient(new[] { throttled.Url, good.Url }, timeoutMs: 5000, failoverThreshold: 1,
            clock: null, traceClock: () => unixMs, traceLog: lines.Add);

        Assert.NotNull(await client.Call("condenser_api", "get_accounts", new JsonArray()));

        Assert.Equal(1, throttled.Hits);
        Assert.Equal(1, good.Hits);
        unixMs += 60_000 + NodeTrace.DefaultGraceMs;
        client.Trace.Flush();
        Assert.Equal(2, lines.Count);
        Assert.Contains(" rl=1,", lines.Single(l => l.Contains("node=127.0.0.1:" + new Uri(throttled.Url).Port + " ")));
        Assert.Contains(" ok=1,", lines.Single(l => l.Contains("node=127.0.0.1:" + new Uri(good.Url).Port + " ")));
    }

    [Fact]
    public async Task TheNodeTrace_CountsATimeoutApart()
    {
        await using var hung = new StubNode(() => -1);
        long unixMs = 1_700_000_040_000;
        var lines = new List<string>();
        var client = new HiveRpcClient(new[] { hung.Url }, timeoutMs: 200, failoverThreshold: 1,
            clock: null, traceClock: () => unixMs, traceLog: lines.Add);

        await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));

        unixMs += 60_000 + NodeTrace.DefaultGraceMs;
        client.Trace.Flush();
        var line = Assert.Single(lines);
        Assert.Contains(" timeout=1,", line);
        Assert.Contains(" fail=- ", line);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Upstream backend returned an error.")] // a gateway's word on its backend
    public async Task TheNodeTrace_KeepsA5xxApart_WithTheLimitersHeaders(string? says)
    {
        await using var overloaded = says == null ? new StubNode(() => 503)
            : new StubNode(() => -7) { RpcError = (-32603, says), RpcErrorStatus = 503 };
        overloaded.Headers["Server"] = "nginx";
        overloaded.Headers["X-RateLimit-Limit"] = "10";
        await using var good = new StubNode(() => 200);
        long unixMs = 1_700_000_040_000;
        var lines = new List<string>();
        var client = new HiveRpcClient(new[] { overloaded.Url, good.Url }, timeoutMs: 5000, failoverThreshold: 1,
            clock: null, traceClock: () => unixMs, traceLog: lines.Add);

        Assert.NotNull(await client.Call("condenser_api", "get_accounts", new JsonArray()));

        unixMs += 60_000 + NodeTrace.DefaultGraceMs;
        client.Trace.Flush();
        var line = lines.Single(l => l.Contains("node=127.0.0.1:" + new Uri(overloaded.Url).Port + " "));
        Assert.Contains(" e5xx=1,", line);
        Assert.Contains(" fail=- ", line);
        Assert.Contains(" hdr=503|", line);
        Assert.Contains("server:", line);
        Assert.Contains("x-ratelimit-limit:10", line);
    }

    [Fact]
    public async Task TheNodeTrace_SamplesTheHeadersOfAnyRefusal_WithItsStatus()
    {
        // A WAF's 403 is a limiter answer too.
        await using var blocked = new StubNode(() => 403);
        blocked.Headers["Server"] = "cloudflare";
        long unixMs = 1_700_000_040_000;
        var lines = new List<string>();
        var client = new HiveRpcClient(new[] { blocked.Url }, timeoutMs: 5000, failoverThreshold: 1,
            clock: null, traceClock: () => unixMs, traceLog: lines.Add);

        await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));

        unixMs += 60_000 + NodeTrace.DefaultGraceMs;
        client.Trace.Flush();
        var line = Assert.Single(lines);
        Assert.Contains(" fail=1,", line);
        Assert.Contains(" hdr=403|", line);
        Assert.Contains("server:cloudflare", line);
    }

    [Fact]
    public async Task TheNodeTrace_CountsTheV1Fallback_AsASecondRequest()
    {
        // `unknown method`, then the v1 method on the same node: two requests
        // its limiter counted, both answered.
        await using var old = new StubNode(m => m.EndsWith("_v2") ? -6 : 200);
        long unixMs = 1_700_000_040_000;
        var lines = new List<string>();
        var client = new HiveRpcClient(new[] { old.Url }, timeoutMs: 5000, failoverThreshold: 1,
            clock: null, traceClock: () => unixMs, traceLog: lines.Add);

        await client.CallMethod("bridge.get_post_v2", new JsonObject { ["author"] = "a", ["permlink"] = "p" },
            fallback: ("bridge.get_post", new JsonObject { ["author"] = "a", ["permlink"] = "p" }, "bridge.*_v2"));

        Assert.Equal(2, old.Hits);
        unixMs += 60_000 + NodeTrace.DefaultGraceMs;
        client.Trace.Flush();
        var line = Assert.Single(lines);
        Assert.Contains(" sent=2,", line);
        Assert.Contains(" ok=2,", line);
    }

    [Fact]
    public async Task ASuccessClearsAFailurePark()
    {
        // An all-parked pool offers every node; the one that recovers must not
        // be excluded again by its stale park deadline once another node's
        // park lapses.
        var mode = -1;
        await using var flapping = new StubNode(() => mode);
        long now = 0;
        var client = new HiveRpcClient(new[] { flapping.Url }, timeoutMs: 200, failoverThreshold: 1, clock: () => now);
        for (var i = 0; i < 3; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));
        }
        Assert.True(client.HealthSnapshot()[0]!["parked_for_ms"]!.GetValue<long>() > 0);
        // The only node, so it is still offered; it recovers and answers.
        mode = 200;
        await Task.Delay(3500); // let the stub's hung handlers drain before it can answer
        await client.Call("condenser_api", "get_accounts", new JsonArray());
        Assert.Equal(0, client.HealthSnapshot()[0]!["parked_for_ms"]!.GetValue<long>());
        Assert.Equal(0, client.HealthSnapshot()[0]!["consecutive_failures"]!.GetValue<int>());
    }

    [Fact]
    public void DefaultPool_DoesNotCarryTheUnreachableNode()
    {
        // Nodes dropped for never completing a TCP connect. A node that answers
        // nothing costs a full per-node timeout every time the ordering reaches
        // it, which is every cold start and every lapsed park.
        Assert.DoesNotContain(HiveClients.DefaultNodes, n => n.Contains("arcange", StringComparison.Ordinal));
        Assert.DoesNotContain(HiveClients.DefaultNodes, n => n.Contains("3speak", StringComparison.Ordinal));
        Assert.True(HiveClients.DefaultNodes.Count >= 6);
        Assert.Equal(HiveClients.DefaultNodes.Count, HiveClients.DefaultNodes.Distinct().Count());
    }

    [Fact]
    public void DefaultPool_CarriesTheReverifiedNodes()
    {
        // Back in the pool after their metadata stripping was re-checked
        // (2026-11-19); a wider pool spreads this host's per-IP request rate.
        Assert.Contains("https://techcoderx.com", HiveClients.DefaultNodes);
        Assert.Contains("https://hiveapi.actifit.io", HiveClients.DefaultNodes);
    }

    [Fact]
    public async Task ProvenSlowNode_IsDemotedByLatencyEwma()
    {
        // Adopted from @ecency/sdk's NodeHealthTracker: once a node's latency
        // EWMA is trusted (3 samples) and exceeds the unproven prior (1s), an
        // unexplored node is tried first.
        await using var slow = new StubNode(() => -2);   // responds 200 after 1.5s
        await using var fast = new StubNode(() => 200);

        var client = new HiveRpcClient(new[] { slow.Url, fast.Url }, timeoutMs: 5000);

        // three successful-but-slow calls build a trusted ~1500ms EWMA
        for (var i = 0; i < 3; i++)
        {
            await client.Call("condenser_api", "get_accounts", new JsonArray());
        }
        Assert.Equal(3, slow.Hits);
        Assert.Equal(0, fast.Hits);

        // fourth call: slow node scores ~1500 > 1000 prior -> fast node explored first
        await client.Call("condenser_api", "get_accounts", new JsonArray());
        Assert.Equal(3, slow.Hits);
        Assert.True(fast.Hits >= 1);
    }

    // The call-class split, end to end: upstream cost is bimodal, so a node can be
    // the right choice for point reads and the wrong one for feed queries. With a
    // single latency profile per node the ranking is learned from whichever class
    // dominates by count and then used to pick a node for the other.
    [Fact]
    public async Task ANodeSlowOnlyOnFeedQueries_KeepsThePointReadsAndLosesTheFeeds()
    {
        // -2 answers 200 after 1.5s, above the 1s unproven prior; 200 is immediate.
        await using var mixed = new StubNode(m => m.StartsWith("bridge.", StringComparison.Ordinal) ? -2 : 200);
        await using var spare = new StubNode(_ => 200);

        var client = new HiveRpcClient(new[] { mixed.Url, spare.Url }, timeoutMs: 5000, failoverThreshold: 1);

        // Both classes start unproven, so config order sends them to the first node.
        for (var i = 0; i < 3; i++)
        {
            await client.Call("condenser_api", "get_accounts", new JsonArray(), callClass: CallClass.Cheap);
            await client.CallMethod("bridge.get_ranked_posts", new JsonObject(), callClass: CallClass.Heavy);
        }
        Assert.Equal(6, mixed.Hits);
        Assert.Equal(0, spare.Hits);

        // Its heavy profile is now trusted and above the prior, so the next feed
        // query explores the node nothing is known about...
        await client.CallMethod("bridge.get_ranked_posts", new JsonObject(), callClass: CallClass.Heavy);
        Assert.Equal(1, spare.Hits);

        // ...while point reads stay where they are measured to be quick.
        await client.Call("condenser_api", "get_accounts", new JsonArray(), callClass: CallClass.Cheap);
        Assert.Equal(7, mixed.Hits);
        Assert.Equal(1, spare.Hits);

        // Same node, two profiles, learned from their own samples only.
        var view = client.HealthSnapshot()[0]!;
        Assert.Equal(4, view["samples"]!.GetValue<int>());
        Assert.Equal(3, view["heavy_samples"]!.GetValue<int>());
        Assert.True(view["ewma_ms"]!.GetValue<double>() < 1000);
        Assert.True(view["heavy_ewma_ms"]!.GetValue<double>() > 1000);
    }

    [Fact]
    public async Task ACallerThatMakesOnePointReadShape_LeavesTheHeavyProfileEmpty()
    {
        // The default class: a client whose calls are all one shape keeps exactly
        // one profile per node, as it did before classes existed.
        await using var only = new StubNode(() => 200);

        var client = new HiveRpcClient(new[] { only.Url }, timeoutMs: 1500);
        for (var i = 0; i < 3; i++)
        {
            await client.Call("condenser_api", "get_accounts", new JsonArray());
        }

        var view = client.HealthSnapshot()[0]!;
        Assert.Equal(3, view["samples"]!.GetValue<int>());
        Assert.Equal(0, view["heavy_samples"]!.GetValue<int>());
        Assert.Null(view["heavy_ewma_ms"]);
    }

    [Fact]
    public async Task MalformedResultNode_FailsOverWithoutRetry()
    {
        await using var malformed = new StubNode(() => -3); // 200, valid JSON, no result
        await using var good = new StubNode(() => 200);

        var client = new HiveRpcClient(new[] { malformed.Url, good.Url }, timeoutMs: 1500);

        var accounts = await client.GetAccounts(new[] { "good-karma" });

        Assert.NotNull(accounts);
        Assert.Equal("served-by", accounts![0]!["name"]!.GetValue<string>());
        // Validation failure advances immediately — one hit, no same-node retry.
        Assert.Equal(1, malformed.Hits);
        Assert.True(good.Hits >= 1);
    }

    [Fact]
    public async Task MalformedResultNode_IsDemotedOnSubsequentCalls()
    {
        await using var malformed = new StubNode(() => -3);
        await using var good = new StubNode(() => 200);

        var client = new HiveRpcClient(new[] { malformed.Url, good.Url }, timeoutMs: 1500);

        await client.GetAccounts(new[] { "good-karma" });
        var malformedAfterFirst = malformed.Hits;
        await client.GetAccounts(new[] { "good-karma" });

        Assert.Equal(malformedAfterFirst, malformed.Hits); // recent failure: not tried again
        Assert.True(good.Hits >= 2);
    }

    // A node can strip account metadata: balances and reputation are correct but
    // posting_json_metadata comes back empty. That is a well-formed array, so shape
    // validation passes and the latency EWMA happily keeps such a node first —
    // silently blanking portfolio engine/chain token visibility, which is derived
    // entirely from that field. GetAccounts routes around it.
    [Fact]
    public async Task MetadataStrippingNode_IsSkippedForAccountFetches()
    {
        await using var stripped = new StubNode(() => 200) { ServesMetadata = false };
        await using var full = new StubNode(() => 200);

        var client = new HiveRpcClient(new[] { stripped.Url, full.Url }, timeoutMs: 1500);

        var accounts = await client.GetAccounts(new[] { "good-karma" });

        Assert.NotNull(accounts);
        var meta = accounts![0]!["posting_json_metadata"]!.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(meta), "should have used the node serving metadata");
        Assert.Equal(1, stripped.Hits); // consulted once, no same-node retry
        Assert.True(full.Hits >= 1);
    }

    // The preference is soft: an account that genuinely has no metadata looks
    // identical to a stripped response, so once no node can do better the answer
    // is returned rather than failing the request.
    [Fact]
    public async Task NoNodeServesMetadata_StillReturnsTheAccount()
    {
        await using var a = new StubNode(() => 200) { ServesMetadata = false };
        await using var b = new StubNode(() => 200) { ServesMetadata = false };

        var client = new HiveRpcClient(new[] { a.Url, b.Url }, timeoutMs: 1500);

        var accounts = await client.GetAccounts(new[] { "good-karma" });

        Assert.NotNull(accounts);
        Assert.Equal("served-by", accounts![0]!["name"]!.GetValue<string>());
        // The *first* well-formed answer is the floor, not whichever probe ran last.
        Assert.Equal(a.Url, accounts[0]!["port"]!.GetValue<string>());
    }

    [Fact]
    public async Task ANodeThatDoesNotKnowTheAccount_DoesNotTakeItAwayFromOneThatDoes()
    {
        await using var stripped = new StubNode(() => 200) { ServesMetadata = false };
        await using var behind = new StubNode(() => 200) { KnowsTheAccount = false };
        var client = new HiveRpcClient(new[] { stripped.Url, behind.Url }, timeoutMs: 1500);

        Assert.Equal(stripped.Url, (await client.GetAccounts(new[] { "good-karma" }))![0]!["port"]!.GetValue<string>());
        Assert.Equal(1, behind.Hits);
    }

    [Fact]
    public async Task FindAccounts_AsksASecondNodeBeforeAnAccountIsMissing()
    {
        await using var behind = new StubNode(() => 200) { KnowsTheAccount = false };
        await using var good = new StubNode(() => 200) { ServesMetadata = false };
        await using var third = new StubNode(() => 200);
        var client = new HiveRpcClient(new[] { behind.Url, good.Url, third.Url }, timeoutMs: 1500);

        Assert.Equal(good.Url, (await client.FindAccounts(new[] { "newcomer" }))![0]!["port"]!.GetValue<string>());
        // Found: nobody else is asked, whatever it has or lacks.
        Assert.Equal((1, 1, 0), (behind.Hits, good.Hits, third.Hits));

        good.KnowsTheAccount = false;
        Assert.Empty((await client.FindAccounts(new[] { "newcomer" }))!);
        Assert.Equal((2, 2, 0), (behind.Hits, good.Hits, third.Hits));
    }

    [Fact]
    public async Task FindAccounts_DoesNotSayAnAccountIsMissing_WhenNoSecondNodeAnswers()
    {
        await using var behind = new StubNode(() => 200) { KnowsTheAccount = false };
        await using var down = new StubNode(() => 500);
        await using var refusing = new StubNode(() => -4);

        foreach (var second in new[] { down, refusing })
        {
            var client = new HiveRpcClient(new[] { behind.Url, second.Url }, timeoutMs: 1500);
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.FindAccounts(new[] { "newcomer" }));
            Assert.True(HiveRpcClient.IsNodeFailure(ex));
        }

        // A pool of one has nobody else to ask.
        Assert.Empty((await new HiveRpcClient(new[] { behind.Url }, timeoutMs: 1500).FindAccounts(new[] { "newcomer" }))!);
    }

    // The probe is optional, so its failure must not fail the request: an RPC-level
    // error from the node we only consulted to improve on an answer we already hold
    // would otherwise turn a call that previously succeeded into a hard failure.
    [Fact]
    public async Task PreferenceProbeHittingRpcError_StillReturnsTheFirstAnswer()
    {
        await using var stripped = new StubNode(() => 200) { ServesMetadata = false };
        await using var erroring = new StubNode(() => -4);

        var client = new HiveRpcClient(new[] { stripped.Url, erroring.Url }, timeoutMs: 1500);

        var accounts = await client.GetAccounts(new[] { "good-karma" });

        Assert.NotNull(accounts);
        Assert.Equal(stripped.Url, accounts![0]!["port"]!.GetValue<string>());
    }

    // A node answering with scalar entries passes a bare "is an array" check but
    // reads as empty downstream — the same silent blanking a metadata-stripping
    // node causes, so it must fail over rather than be accepted.
    [Fact]
    public async Task ScalarAccountArray_FailsOverAsUnusable()
    {
        await using var scalar = new StubNode(() => -5);
        await using var good = new StubNode(() => 200);

        var client = new HiveRpcClient(new[] { scalar.Url, good.Url }, timeoutMs: 1500);

        var accounts = await client.GetAccounts(new[] { "good-karma" });

        Assert.NotNull(accounts);
        Assert.Equal(good.Url, accounts![0]!["port"]!.GetValue<string>());
        Assert.Equal(1, scalar.Hits); // unusable result advances immediately
    }

    // Probing is bounded: an account with no metadata is a common case that no node
    // can satisfy, so the pool must not be swept on every such request.
    [Fact]
    public async Task MetadataPreference_ProbesAtMostTwoNodes()
    {
        await using var a = new StubNode(() => 200) { ServesMetadata = false };
        await using var b = new StubNode(() => 200) { ServesMetadata = false };
        await using var c = new StubNode(() => 200) { ServesMetadata = false };
        await using var d = new StubNode(() => 200) { ServesMetadata = false };

        var client = new HiveRpcClient(new[] { a.Url, b.Url, c.Url, d.Url }, timeoutMs: 1500);

        Assert.NotNull(await client.GetAccounts(new[] { "good-karma" }));

        Assert.Equal(2, a.Hits + b.Hits + c.Hits + d.Hits);
    }

    [Fact]
    public async Task AllNodesMalformed_ThrowsNamingTheNode()
    {
        await using var bad1 = new StubNode(() => -3);
        await using var bad2 = new StubNode(() => -3);

        var client = new HiveRpcClient(new[] { bad1.Url, bad2.Url }, timeoutMs: 1500);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            client.GetAccounts(new[] { "good-karma" }));
        Assert.Contains("unusable", ex.Message);
        Assert.Contains("http://127.0.0.1:", ex.Message); // node URL for diagnosability
    }

    [Fact]
    public async Task AWhollyThrottledPool_CostsOneUpstreamCallPerLookup()
    {
        // A 429 parks the node; calling every parked node anyway turns one lookup
        // into one 429 per node while the whole pool is throttling us, which is
        // exactly the load the park exists to shed. Within the parks, a lookup
        // may probe ONE parked node, never all of them.
        await using var a = new StubNode(() => 429);
        await using var b = new StubNode(() => 429);
        await using var c = new StubNode(() => 429);
        long now = 0;
        var client = new HiveRpcClient(new[] { a.Url, b.Url, c.Url }, timeoutMs: 500, failoverThreshold: 1, clock: () => now);

        await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));
        Assert.Equal(3, a.Hits + b.Hits + c.Hits); // unparked at the start: each asked once

        now += 1_000; // well inside every park
        await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));
        Assert.Equal(4, a.Hits + b.Hits + c.Hits);
    }

    [Fact]
    public async Task AWhollyThrottledPool_ThrowsUpstreamRateLimited_WithTheShortestPark()
    {
        await using var a = new StubNode(() => 429);
        await using var b = new StubNode(() => 429);
        long now = 0;
        var client = new HiveRpcClient(new[] { a.Url, b.Url }, timeoutMs: 500, failoverThreshold: 1, clock: () => now);

        var first = await Assert.ThrowsAsync<HiveRpcClient.UpstreamRateLimitedException>(() =>
            client.Call("condenser_api", "get_accounts", new JsonArray()));
        Assert.True(first.RetryAfterMs > 0);

        // Skipped as parked counts as throttled too, not as "no nodes".
        now += 4_000;
        var second = await Assert.ThrowsAsync<HiveRpcClient.UpstreamRateLimitedException>(() =>
            client.Call("condenser_api", "get_accounts", new JsonArray()));
        Assert.InRange(second.RetryAfterMs, 1, first.RetryAfterMs);
    }

    [Fact]
    public async Task ThrottledAndDown_IsNotReportedAsThrottled()
    {
        // A node that is down is a different failure: callers must not be told
        // to back off and come back when part of the reason is an outage.
        await using var throttled = new StubNode(() => 429);
        await using var down = new StubNode(() => 500);
        var client = new HiveRpcClient(new[] { throttled.Url, down.Url }, timeoutMs: 500, failoverThreshold: 1);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));
        Assert.IsNotType<HiveRpcClient.UpstreamRateLimitedException>(ex);
    }

    [Fact]
    public async Task AParkedDeadNodeAndAThrottledNode_IsNotReportedAsThrottled()
    {
        // A node already parked for failing is left out of the ordering, so it
        // never fails inside the call; it is still an outage, not throttling.
        await using var dead = new StubNode(() => -1);
        await using var throttled = new StubNode(() => 429);
        long now = 0;
        var client = new HiveRpcClient(new[] { dead.Url, throttled.Url }, timeoutMs: 200, failoverThreshold: 1, clock: () => now);
        for (var i = 0; i < 3; i++)
        {
            if (i > 0) now += 61_000; // past the throttled node's park, inside nothing
            await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));
        }
        Assert.True(client.HealthSnapshot()[0]!["parked_for_ms"]!.GetValue<long>() > 0);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));
        Assert.IsNotType<HiveRpcClient.UpstreamRateLimitedException>(ex);
    }

    [Fact]
    public async Task AParkedNode_StillServes_OnceEveryUnparkedNodeHasFailed()
    {
        // The one-probe allowance is what keeps a throttled pool recoverable:
        // a node whose limit has lifted early is found before its park ends.
        var throttledStatus = 429;
        await using var throttled = new StubNode(() => throttledStatus);
        await using var down = new StubNode(() => 500);
        long now = 0;
        var client = new HiveRpcClient(new[] { throttled.Url, down.Url }, timeoutMs: 500, failoverThreshold: 1, clock: () => now);

        await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));
        throttledStatus = 200;
        now += 1_000;
        var result = await client.Call("condenser_api", "get_accounts", new JsonArray());
        Assert.Equal("served-by", result![0]!["name"]!.GetValue<string>());
        Assert.Equal(2, throttled.Hits);
    }

    [Fact]
    public async Task ANodeThrottledMidCall_DoesNotTakeTheProbeFromTheSoonestPark()
    {
        // The ordering is a snapshot. A node another call parks while this one
        // runs is the furthest from lapsing, so it must not take the single
        // probe; the soonest-lapsing parked node gets it.
        HiveRpcClient client = null!;
        long now = 0;
        await using var a = new StubNode(() => { client.Health.RecordRateLimited(1, null); return 500; });
        await using var b = new StubNode(() => 429);
        await using var c = new StubNode(() => 200);
        client = new HiveRpcClient(new[] { a.Url, b.Url, c.Url }, timeoutMs: 500, failoverThreshold: 1, clock: () => now);
        client.Health.RecordRateLimited(2, null); // c parked first: lapses first
        now = 5_000;

        var result = await client.Call("condenser_api", "get_accounts", new JsonArray());
        Assert.Equal("served-by", result![0]!["name"]!.GetValue<string>());
        Assert.Equal(0, b.Hits);
        Assert.Equal(1, c.Hits);
    }

    [Fact]
    public async Task ARefusedProbe_PassesToTheNextParkedNode()
    {
        // c is parked (soonest) after this call's snapshot and deferred; then,
        // still inside the pass, it goes down. At probe time it is refused with
        // no request sent, so the probe passes to the next parked node, b.
        HiveRpcClient client = null!;
        long now = 0;
        await using var a = new StubNode(() => { client.Health.RecordRateLimited(1, 1); return 500; });
        await using var c = new StubNode(() => 200);
        await using var d = new StubNode(() =>
        {
            for (var i = 0; i < 3; i++) client.Health.RecordFailure(1, 10, CallClass.Cheap, timedOut: true);
            return 500;
        });
        await using var b = new StubNode(() => 200);
        client = new HiveRpcClient(new[] { a.Url, c.Url, d.Url, b.Url }, timeoutMs: 500, failoverThreshold: 1, clock: () => now);
        client.Health.RecordRateLimited(3, null); // b parked before the call: last in the snapshot

        var result = await client.Call("condenser_api", "get_accounts", new JsonArray());
        Assert.Equal("served-by", result![0]!["name"]!.GetValue<string>());
        Assert.Equal(0, c.Hits);
        Assert.Equal(1, b.Hits);
    }

    [Fact]
    public async Task ANodeDownAndThrottled_IsAnOutage_EvenAfterTheProbeIsSpent()
    {
        HiveRpcClient client = null!;
        long now = 0;
        await using var x = new StubNode(() =>
        {
            client.Health.RecordRateLimited(1, null);
            client.Health.RecordRateLimited(2, null);
            for (var i = 0; i < 3; i++) client.Health.RecordFailure(2, 10, CallClass.Cheap, timedOut: true);
            return 429;
        });
        await using var y = new StubNode(() => 429);
        await using var z = new StubNode(() => 429);
        client = new HiveRpcClient(new[] { x.Url, y.Url, z.Url }, timeoutMs: 500, failoverThreshold: 1, clock: () => now);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.Call("condenser_api", "get_accounts", new JsonArray()));
        Assert.IsNotType<HiveRpcClient.UpstreamRateLimitedException>(ex);
    }

    [Fact]
    public async Task RetryAfter_CountsAParkThatLapsedDuringTheCall()
    {
        // The first node's park lapses while the second is answering: it can
        // serve now, so the advised wait is the minimum, not the second's park.
        long now = 0;
        await using var a = new StubNode(() => 429);
        await using var b = new StubNode(() => { now += 11_000; return 429; });
        var client = new HiveRpcClient(new[] { a.Url, b.Url }, timeoutMs: 500, failoverThreshold: 1, clock: () => now);

        var ex = await Assert.ThrowsAsync<HiveRpcClient.UpstreamRateLimitedException>(() =>
            client.Call("condenser_api", "get_accounts", new JsonArray()));
        Assert.Equal(1, ex.RetryAfterMs);
    }

    [Fact]
    public async Task AllNodesDown_Throws()
    {
        await using var bad1 = new StubNode(() => 500);
        await using var bad2 = new StubNode(() => 502);

        var client = new HiveRpcClient(new[] { bad1.Url, bad2.Url }, timeoutMs: 1000, failoverThreshold: 1);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            client.Call("condenser_api", "get_accounts", new JsonArray()));
    }

    private static readonly JsonArray NoParams = new();

    private static Task<JsonNode?> GetAccounts(HiveRpcClient client) =>
        client.Call("condenser_api", "get_accounts", NoParams.DeepClone());

    private static long Stat(HiveRpcClient client, int node, string name) =>
        client.HealthSnapshot()[node]![name]!.GetValue<long>();

    [Fact]
    public async Task ANodeWhoseBackendIsDown_IsPassedOver_AndLosesItsPlace()
    {
        // It answers every call at once with an error of its own, under HTTP 200.
        // Taken for an answer, that made it the quickest node of the pool.
        var broken = false;
        await using var first = new StubNode(() => broken ? -7 : 200);
        await using var second = new StubNode(() => 200);
        await using var third = new StubNode(() => 200);
        var client = new HiveRpcClient(new[] { first.Url, second.Url, third.Url }, timeoutMs: 1500,
            failoverThreshold: 2, clock: () => 1);
        for (var i = 0; i < 3; i++) await GetAccounts(client);
        Assert.Equal(3, first.Hits);

        broken = true;
        for (var i = 0; i < 20; i++) Assert.NotNull(await GetAccounts(client));

        // Asked once, not a second time on the spot, and not again while the mark lasts.
        Assert.Equal(4, first.Hits);
        Assert.Equal(1, Stat(client, 0, "failures"));
        Assert.True(client.HealthSnapshot()[0]!["recent_failure"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(-32603, "Internal Error")]
    [InlineData(-32603, "Upstream backend returned an error.")]
    [InlineData(-32000, "Server error")]
    [InlineData(-32000, "Unknown exception")]
    [InlineData(-32003, "Unable to acquire database lock")]
    [InlineData(-32602, "Unable to parse endpoint data.")]
    [InlineData(-32600, "Received an invalid response from the endpoint.")]
    [InlineData(-32700, "Unable to send request to endpoint.")]
    [InlineData(1000, "Request Timeout")]
    [InlineData(1100, "Upstream response error")]
    public async Task AnErrorOfTheNodeItself_IsServedByTheNextNode_AndCountsAgainstTheFirst(int code, string message)
    {
        await using var broken = new StubNode(() => -7) { RpcError = (code, message) };
        await using var good = new StubNode(() => 200);
        var client = new HiveRpcClient(new[] { broken.Url, good.Url }, timeoutMs: 1500);

        var result = await GetAccounts(client);

        Assert.Equal(good.Url, result![0]!["port"]!.GetValue<string>());
        Assert.Equal(1, broken.Hits);
        Assert.Equal(1, Stat(client, 0, "failures"));
        Assert.Equal(0, Stat(client, 0, "ok"));
    }

    [Theory]
    [InlineData(-32602, "Assert Exception:Post a/internal-error does not exist")]
    [InlineData(-32602, "Assert Exception:Post a/Could not find API x does not exist")]
    [InlineData(-32602, "Invalid parameters")]
    [InlineData(-31999, "Invalid parameters")]
    [InlineData(-32003, "Assert Exception:start.size() == 3: bad key")]
    [InlineData(-32000, "Parse Error:Couldn't parse uint64_t")]
    [InlineData(-32000, "Bad Cast:Invalid cast from type 'string_type' to Array")]
    [InlineData(-32700, "Parse error")]
    [InlineData(-32600, "Invalid JSON-RPC")]
    public async Task AnErrorAboutTheRequest_IsTheAnswer_AndNoOtherNodeIsAsked(int code, string message)
    {
        await using var first = new StubNode(() => -7) { RpcError = (code, message) };
        await using var second = new StubNode(() => 200);
        var client = new HiveRpcClient(new[] { first.Url, second.Url }, timeoutMs: 1500);

        var ex = await Assert.ThrowsAsync<HiveRpcClient.RpcException>(() => GetAccounts(client));

        Assert.Equal(message, ex.Message);
        Assert.Equal(1, first.Hits);
        Assert.Equal(0, second.Hits);
        Assert.Equal(1, Stat(client, 0, "ok"));
        Assert.Equal(0, Stat(client, 0, "failures"));
    }

    [Theory]
    [InlineData(-32601, "Method not found")]
    [InlineData(-32601, "Api not found bridge")]
    [InlineData(-32602, "Assert Exception:unknown method: bridge_apiget_profile")]
    [InlineData(-32602, "Assert Exception:unknown method: bridge.get_profile")]
    [InlineData(-32002, "Assert Exception:api_itr != data._registered_apis.end(): Could not find API bridge")]
    [InlineData(-32002, "Assert Exception:method_itr != api_itr->second.end(): Could not find method get_profile")]
    [InlineData(-32000, "Assert Exception:false: Supported by hivemind")]
    [InlineData(-32603, "Unable to map request to endpoint.")]
    public async Task ANodeThatDoesNotOfferAMethod_IsPassedOverForItOnly(int code, string message)
    {
        await using var partial = new StubNode(m => m == "bridge.get_profile" ? -7 : 200) { RpcError = (code, message) };
        await using var full = new StubNode(() => 200);
        var client = new HiveRpcClient(new[] { partial.Url, full.Url }, timeoutMs: 1500);

        for (var i = 0; i < 3; i++) await GetAccounts(client); // the first node leads the pool

        for (var i = 0; i < 2; i++)
        {
            var served = await client.CallMethod("bridge.get_profile", new JsonObject { ["account"] = "a" });
            Assert.Equal(full.Url, served![0]!["port"]!.GetValue<string>());
        }
        // Once for each of the two, no second try on the spot.
        Assert.Equal(3 + 2, partial.Hits);

        // Its other methods are still asked there first: the lack is no failure.
        Assert.Equal(0, Stat(client, 0, "failures"));
        Assert.Equal(0, Stat(client, 0, "parked_for_ms"));
        Assert.Equal(partial.Url, (await GetAccounts(client))![0]!["port"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("condenser_apiget_following")]
    [InlineData("condenser_api.get_following")]
    public async Task TheLegacyForm_AlsoGoesOnFromANodeWithoutTheMethod(string named)
    {
        await using var partial = new StubNode(() => -7) { RpcError = (-32602, $"Assert Exception:unknown method: {named}") };
        await using var full = new StubNode(() => 200);
        var client = new HiveRpcClient(new[] { partial.Url, full.Url }, timeoutMs: 1500);

        Assert.NotNull(await client.Call("condenser_api", "get_following", NoParams.DeepClone()));

        Assert.Equal((1, 1), (partial.Hits, full.Hits));
        Assert.Equal(0, Stat(client, 0, "ok"));
    }

    [Fact]
    public async Task AGatewayWithoutTheRoute_KeepsItsPlace_AlsoUnderA404()
    {
        await using var partial = new StubNode(m => m == "bridge.get_profile" ? -7 : 200)
            { RpcError = (-32603, "Unable to map request to endpoint."), RpcErrorStatus = 404 };
        await using var full = new StubNode(() => 200);
        var client = new HiveRpcClient(new[] { partial.Url, full.Url }, timeoutMs: 1500);

        Assert.NotNull(await client.CallMethod("bridge.get_profile", new JsonObject()));

        Assert.Equal((1, 1), (partial.Hits, full.Hits));
        Assert.Equal(0, Stat(client, 0, "failures"));
    }

    [Theory]
    [InlineData(500, -32602, "Unable to parse endpoint data.")]
    [InlineData(500, -32600, "Received an invalid response from the endpoint.")]
    [InlineData(503, -32700, "Unable to send request to endpoint.")]
    [InlineData(502, -32603, "Upstream backend returned an error.")]
    public async Task AGatewaysErrorOfItsBackend_IsReadUnderItsHttpStatus(int status, int code, string message)
    {
        await using var broken = new StubNode(() => -7) { RpcError = (code, message), RpcErrorStatus = status };
        await using var alike = new StubNode(() => -7) { RpcError = (code, message), RpcErrorStatus = status };
        await using var good = new StubNode(() => 200);

        var client = new HiveRpcClient(new[] { broken.Url, good.Url }, timeoutMs: 1500);
        Assert.NotNull(await GetAccounts(client));
        Assert.Equal(1, broken.Hits);
        Assert.Equal(1, Stat(client, 0, "failures"));

        // Every node alike: it is about the request, no node is marked.
        client = new HiveRpcClient(new[] { broken.Url, alike.Url }, timeoutMs: 1500);
        var ex = await Assert.ThrowsAsync<HiveRpcClient.RpcException>(() => GetAccounts(client));
        Assert.Equal(message, ex.Message);
        Assert.Equal((0L, 0L), (Stat(client, 0, "failures"), Stat(client, 1, "failures")));
    }

    [Fact]
    public async Task ANodeThatAnsweredSinceItsFault_IsNotMarkedByTheOlderFault()
    {
        // The fault counts once the next node answered; meanwhile the node may be well again.
        var asked = 0;
        using var secondMayAnswer = new ManualResetEventSlim();
        await using var recovered = new StubNode(() => Interlocked.Increment(ref asked) == 1 ? -7 : 200);
        await using var slow = new StubNode(() => { secondMayAnswer.Wait(5000); return 200; });
        var client = new HiveRpcClient(new[] { recovered.Url, slow.Url }, timeoutMs: 5000);

        var first = GetAccounts(client);
        while (slow.Hits == 0) await Task.Delay(5);
        Assert.NotNull(await GetAccounts(client));
        secondMayAnswer.Set();
        Assert.NotNull(await first);

        Assert.Equal(1, Stat(client, 0, "failures"));
        Assert.Equal(0, client.HealthSnapshot()[0]!["consecutive_failures"]!.GetValue<int>());
    }

    [Fact]
    public async Task AnyOtherErrorUnderAnHttpStatus_IsStillTheNodeFailing()
    {
        await using var refusing = new StubNode(() => -7) { RpcError = (-32602, "Invalid parameters"), RpcErrorStatus = 500 };
        await using var good = new StubNode(() => 200);
        var client = new HiveRpcClient(new[] { refusing.Url, good.Url }, timeoutMs: 1500, failoverThreshold: 1);

        Assert.NotNull(await GetAccounts(client));
        Assert.Equal(1, Stat(client, 0, "failures"));
    }

    [Theory]
    [InlineData(-32601, "Method not found")]
    [InlineData(-32002, "Assert Exception:method_itr != api_itr->second.end(): Could not find method get_post_v2")]
    public async Task TheOlderTwin_IsAsked_HoweverANodeSaysItLacksTheNewMethod(int code, string message)
    {
        await using var old = new StubNode(m => m.EndsWith("_v2") ? -7 : 200) { RpcError = (code, message) };
        var client = new HiveRpcClient(new[] { old.Url }, timeoutMs: 1500, failoverThreshold: 1);

        for (var i = 0; i < 2; i++)
        {
            Assert.NotNull(await client.CallMethod("bridge.get_post_v2", new JsonObject(),
                fallback: ("bridge.get_post", new JsonObject(), "bridge.*_v2")));
        }

        // The new method once, then the older one directly.
        Assert.Equal(3, old.Hits);
    }

    [Fact]
    public async Task ANodeThatHasNeitherOfTheTwins_IsPassedOver()
    {
        await using var neither = new StubNode(m => m.EndsWith("_v2") ? -6 : -7)
            { RpcError = (-32602, "Assert Exception:unknown method: bridge.get_post") };
        await using var good = new StubNode(() => 200);
        var client = new HiveRpcClient(new[] { neither.Url, good.Url }, timeoutMs: 1500, failoverThreshold: 1);

        Assert.NotNull(await client.CallMethod("bridge.get_post_v2", new JsonObject(),
            fallback: ("bridge.get_post", new JsonObject(), "bridge.*_v2")));
        Assert.Equal((2, 1), (neither.Hits, good.Hits));
    }

    [Fact]
    public async Task ANodeWithoutTheMethodAmongThrottledOnes_IsThrottling()
    {
        await using var partial = new StubNode(() => -7) { RpcError = (-32601, "Method not found") };
        await using var throttled = new StubNode(() => 429);
        var client = new HiveRpcClient(new[] { partial.Url, throttled.Url }, timeoutMs: 500, failoverThreshold: 1);

        await Assert.ThrowsAsync<HiveRpcClient.UpstreamRateLimitedException>(() => GetAccounts(client));
    }

    [Fact]
    public async Task AnErrorEveryNodeGivesAlike_ReachesTheCaller_AndCountsAgainstNoNode()
    {
        // One request that every backend stumbles over must not cost the pool its order.
        await using var a = new StubNode(() => -7);
        await using var b = new StubNode(() => -7);
        await using var c = new StubNode(() => -7);
        var client = new HiveRpcClient(new[] { a.Url, b.Url, c.Url }, timeoutMs: 1500);

        for (var i = 0; i < 4; i++)
        {
            var ex = await Assert.ThrowsAsync<HiveRpcClient.RpcException>(() => GetAccounts(client));
            Assert.Equal("Internal Error", ex.Message);
        }

        // Each node once per call, no same-node retry.
        Assert.Equal((4, 4, 4), (a.Hits, b.Hits, c.Hits));
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(0, Stat(client, i, "failures"));
            Assert.Equal(0, Stat(client, i, "parked_for_ms"));
        }
    }

    [Fact]
    public async Task ANodeFailure_CountsAlsoWhenTheNextNodeRefusesTheRequest()
    {
        await using var broken = new StubNode(() => -7);
        await using var good = new StubNode(() => -7) { RpcError = (-32602, "Assert Exception:Post a/b does not exist") };
        var client = new HiveRpcClient(new[] { broken.Url, good.Url }, timeoutMs: 1500);

        var ex = await Assert.ThrowsAsync<HiveRpcClient.RpcException>(() => GetAccounts(client));

        Assert.Equal("Assert Exception:Post a/b does not exist", ex.Message);
        Assert.Equal(1, Stat(client, 0, "failures"));
        Assert.Equal(1, Stat(client, 1, "ok"));
    }

    [Fact]
    public async Task ABrokenNodeAmongThrottledOnes_IsNotReportedAsThrottling()
    {
        await using var broken = new StubNode(() => -7);
        await using var throttled = new StubNode(() => 429);
        var client = new HiveRpcClient(new[] { broken.Url, throttled.Url }, timeoutMs: 500, failoverThreshold: 1);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => GetAccounts(client));

        Assert.IsNotType<HiveRpcClient.UpstreamRateLimitedException>(ex);
    }

    [Fact]
    public async Task PreferenceProbeHittingABrokenNode_GoesOnToTheNext()
    {
        await using var stripped = new StubNode(() => 200) { ServesMetadata = false };
        await using var broken = new StubNode(() => -7);
        await using var full = new StubNode(() => 200);
        var client = new HiveRpcClient(new[] { stripped.Url, broken.Url, full.Url }, timeoutMs: 1500);

        var accounts = await client.GetAccounts(new[] { "good-karma" });

        Assert.Equal(full.Url, accounts![0]!["port"]!.GetValue<string>());
        Assert.Equal(1, Stat(client, 1, "failures"));
    }

    [Fact]
    public async Task PreferenceProbeHittingOnlyABrokenNode_StillReturnsTheFirstAnswer()
    {
        await using var stripped = new StubNode(() => 200) { ServesMetadata = false };
        await using var broken = new StubNode(() => -7);
        var client = new HiveRpcClient(new[] { stripped.Url, broken.Url }, timeoutMs: 1500);

        var accounts = await client.GetAccounts(new[] { "good-karma" });

        Assert.Equal(stripped.Url, accounts![0]!["port"]!.GetValue<string>());
        // Another node did answer this request, so the failure is the node's.
        Assert.Equal(1, Stat(client, 1, "failures"));
    }
}
