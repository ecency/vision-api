using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

namespace EcencyApi.Infrastructure;

/// <summary>
/// JSON-RPC client for Hive nodes with health-aware failover. The per-node
/// health state and pool ordering live in <see cref="NodeHealthTracker"/>
/// (shared with the Hive-Engine client); this class adds the Hive call
/// semantics:
///
///  - An RPC-level error (JSON error field) about the request surfaces
///    immediately without failover (dhive semantics: every node would say the
///    same). One in which the node says that its own backend failed, or that it
///    does not serve the method, asks the next node (see RpcErrorKind). A call
///    can therefore reach several nodes, as it does after a timeout: this client
///    is for reads, not for broadcasts.
///  - Overload statuses (429/502/503/504) advance to the next node immediately
///    instead of burning a same-node retry.
///  - Only one node parked for a 429 is asked per call (the one whose park
///    lapses soonest, chosen after every unparked node was tried): while the whole pool throttles
///    this host, a call reaches one node instead of all of them. A call that
///    failed only on 429s throws <see cref="UpstreamRateLimitedException"/>.
///  - An `unknown method` answer to a call that names a fallback method asks
///    the same node the fallback, and marks the node and the method's family
///    for a while (CallMethod).
///
/// Latency is tracked per call class (see <see cref="CallClass"/>) because the
/// reads made through this client are bimodal in cost. Failure state is not: it
/// stays node-wide.
///
/// Not adopted (overkill at proxy call rates): request hedging, per-API failure
/// profiles, and head-block staleness checks.
/// </summary>
public sealed class HiveRpcClient
{
    private readonly string[] _nodes;
    private readonly int _timeoutMs;
    private readonly int _failoverThreshold;
    private readonly NodeHealthTracker _health;
    private readonly Func<long> _traceClock;
    // Upstream requests in flight per node, for the trace.
    private readonly int[] _inFlight;
    private readonly Func<long> _clock;
    private int _seq;

    /// <summary>Test seam: the pool's health state, to stage parks mid-call.</summary>
    internal NodeHealthTracker Health => _health;

    // Per node, the fallback families it answered `unknown method` for and until
    // when (on _clock). Bounded by nodes x families; see CallMethod.
    private readonly ConcurrentDictionary<(int Node, string Family), long> _lacksUntil = new();

    // timeoutMs 2000 / failoverThreshold 2 mirror the dhive Client options the
    // Node service constructed its clients with.
    /// <param name="name">Names this pool in the node trace's log lines.</param>
    public HiveRpcClient(string[] nodes, int timeoutMs = 2000, int failoverThreshold = 2, string name = "default")
        : this(nodes, timeoutMs, failoverThreshold, null, name: name)
    {
    }

    /// <param name="clock">Test seam for the health tracker's notion of time.</param>
    /// <param name="traceClock">Test seam: unix ms for the node trace.</param>
    /// <param name="traceLog">Test seam: where the node trace writes its lines.</param>
    internal HiveRpcClient(string[] nodes, int timeoutMs, int failoverThreshold, Func<long>? clock,
        Func<long>? traceClock = null, Action<string>? traceLog = null, string name = "default")
    {
        _nodes = nodes;
        _timeoutMs = timeoutMs;
        _failoverThreshold = Math.Max(1, failoverThreshold);
        _health = new NodeHealthTracker(nodes.Length, clock);
        _clock = clock ?? (() => Environment.TickCount64);
        _traceClock = traceClock ?? NodeTrace.MonotonicUnixMs();
        _inFlight = new int[nodes.Length];
        // host[:port], so nodes on one host stay apart.
        Trace = new NodeTrace(
            nodes.Select(n => Uri.TryCreate(n, UriKind.Absolute, out var u) ? u.Authority : n).ToArray(),
            _traceClock, traceLog ?? Console.WriteLine, name,
            // A request ends within the timeout (its body read included); the rest is scheduling slack.
            graceMs: timeoutMs + 5_000L);
        // Tests flush by hand; the service logs due minutes from a timer, never a request.
        if (traceLog == null) _traceFlusher = Trace.StartFlushing(TimeSpan.FromSeconds(5));
    }

    private readonly IDisposable? _traceFlusher;

    /// <summary>Per-node, per-second upstream requests and outcomes; see NodeTrace.</summary>
    internal NodeTrace Trace { get; }

    public IReadOnlyList<string> Nodes => _nodes;

    /// <summary>
    /// The nodes this client has rate-limit parked, as `authority=ms` pairs joined
    /// by commas (authority is host plus any non-default port, the form a
    /// consumer's node URL reduces to), or null when none is. Lets a consumer that
    /// falls back to its own pool from the same address skip a node that is
    /// throttling that address, instead of drawing the same 429 itself. Failure
    /// parks are left out: they follow this client's own timeouts, which a
    /// consumer with longer ones need not share.
    /// </summary>
    public string? RateLimitedNodesHeader()
    {
        var parked = _health.RateLimitedForMsAll();
        System.Text.StringBuilder? sb = null;
        for (var i = 0; i < parked.Length; i++)
        {
            if (parked[i] <= 0) continue;
            sb ??= new System.Text.StringBuilder();
            if (sb.Length > 0) sb.Append(',');
            sb.Append(Uri.TryCreate(_nodes[i], UriKind.Absolute, out var u) ? u.Authority : _nodes[i])
              .Append('=')
              .Append(parked[i].ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return sb?.ToString();
    }

    /// <summary>
    /// Per-node health for an internal stats endpoint: which node carries the
    /// traffic, which one times out, which one is parked. Hosts only; these are
    /// the public node names, nothing about this deployment.
    /// </summary>
    public JsonArray HealthSnapshot()
    {
        var arr = new JsonArray();
        foreach (var v in _health.Snapshot())
        {
            var node = new JsonObject
            {
                ["node"] = Uri.TryCreate(_nodes[v.Index], UriKind.Absolute, out var u) ? u.Host : _nodes[v.Index],
                ["calls"] = v.Calls,
                ["ok"] = v.Successes,
                ["failures"] = v.Failures,
                ["timeouts"] = v.Timeouts,
                ["rate_limited"] = v.RateLimits,
            };
            // One EWMA per call class (see CallClass): the pool is ordered from
            // the profile of the class being called, so both must be readable to
            // tell "this node is slow" from "this node is slow at feed queries".
            // ewma_ms/samples stay the cheap class, which is what they have always
            // reported in practice, since cheap calls dominate by count.
            var cheap = v.Latency.First(l => l.Class == CallClass.Cheap);
            var heavy = v.Latency.First(l => l.Class == CallClass.Heavy);
            node["ewma_ms"] = cheap.EwmaMs is { } ce ? JsonValue.Create(Math.Round(ce, 1)) : null;
            node["samples"] = cheap.Samples;
            node["heavy_ewma_ms"] = heavy.EwmaMs is { } he ? JsonValue.Create(Math.Round(he, 1)) : null;
            node["heavy_samples"] = heavy.Samples;
            node["consecutive_failures"] = v.ConsecutiveFailures;
            node["recent_failure"] = v.RecentFailure;
            node["rate_limited_for_ms"] = v.RateLimitedForMs;
            node["parked_for_ms"] = v.FailureParkedForMs;
            node["failure_rate"] = Math.Round(v.FailureRate, 3);
            // Families this node is asked the fallback for until its mark lapses.
            var unsupported = new JsonArray();
            foreach (var m in UnsupportedFamilies(v.Index)) unsupported.Add(m);
            node["unsupported"] = unsupported;
            arr.Add(node);
        }
        return arr;
    }

    public sealed class RpcException : Exception
    {
        /// <summary>The JSON-RPC error code, when the error carried one.</summary>
        public double? Code { get; }

        /// <summary>The HTTP status and limiter headers of an error that came under one.</summary>
        internal int? StatusCode { get; init; }
        internal string? LimitHeaders { get; init; }

        public RpcException(string message, double? code = null) : base(message) { Code = code; }
    }

    private static long NowMs => Environment.TickCount64;

    /// <summary>How many nodes may be consulted to satisfy a soft result
    /// preference before the first well-formed answer is accepted as-is.</summary>
    private const int MaxPreferenceProbes = 2;

    /// <summary>How long a node that answered `unknown method` is asked the
    /// fallback for the whole family. Long enough that a node lacking the family
    /// costs a cold round of wasted round trips once per half hour, short enough
    /// that a node upgraded in place is used for the new methods again within the
    /// half hour, with no restart.</summary>
    internal const long UnsupportedMethodTtlMs = 30 * 60 * 1000;

    // ---- calls -------------------------------------------------------------

    /// <param name="validateResult">Optional shape check for the RPC result. A node
    /// can return 200 with valid JSON that carries neither an error nor a usable
    /// result (observed in production as multi-hour windows of get_accounts
    /// yielding no array); without validation that response counts as a SUCCESS,
    /// so the health tracker keeps the poisoned node ranked first for the whole
    /// window. A failed check is treated as node failure and fails over.</param>
    /// <param name="preferResult">Optional *soft* check: the result is well-formed
    /// but this node cannot serve the caller's needs. Unlike validateResult this is
    /// not a health signal — the node is fine for other calls — so it is neither
    /// retried nor marked unhealthy; we simply move on and keep its answer. If no
    /// node satisfies the preference, the first such answer is returned rather than
    /// throwing, so the caller is never worse off than without the preference.
    ///
    /// Exists because some Hive nodes serve accounts with account metadata stripped:
    /// balances and reputation are correct, posting_json_metadata is empty. That is a
    /// valid 200 with a usable array, so shape validation passes and the latency EWMA
    /// keeps such a node ranked first — silently blanking every metadata-derived
    /// feature (portfolio engine/chain token visibility) with no error and no log.</param>
    /// <param name="callClass">Which latency profile this call's timings belong
    /// to. That profile is also the one the pool is ordered from for this call.
    /// Defaults to Cheap, so a caller that makes one shape of call keeps exactly
    /// one profile per node.</param>
    public Task<JsonNode?> Call(string api, string method, JsonNode @params,
        Func<JsonNode?, bool>? validateResult = null,
        Func<JsonNode?, bool>? preferResult = null,
        CallClass callClass = CallClass.Cheap)
    {
        // The legacy `call` envelope the Node service always sent. hived resolves
        // it for its own APIs (condenser_api, database_api); hivemind's `bridge`
        // is not one of them, so bridge reads must use CallMethod.
        var request = new JsonObject
        {
            ["id"] = Interlocked.Increment(ref _seq),
            ["jsonrpc"] = "2.0",
            ["method"] = "call",
            ["params"] = new JsonArray(api, method, @params),
        };
        return Send(request, $"{api}.{method}", validateResult, preferResult, callClass);
    }

    /// <summary>
    /// The modern JSON-RPC form, `"method": "bridge.get_post"` with the params
    /// as given, which jussi/HAF route to hived or hivemind by prefix. Needed
    /// for every hivemind (`bridge`) read; works for condenser_api too.
    /// </summary>
    /// <param name="fallback">An older method serving the same read, for nodes
    /// that do not have this one yet, and the family of new methods that ship
    /// together (one verdict covers them all). A node that answers `unknown
    /// method` is not failed over: it is asked the fallback at once, in the same
    /// attempt, and is asked the fallback directly for
    /// <see cref="UnsupportedMethodTtlMs"/>. Each call decides on its own and
    /// never waits on another: calls that reach an unmarked node together each
    /// ask the new method, and an `unknown method` comes back in one fast round
    /// trip, so a cold round of those per node per TTL is cheap, while tying
    /// readers to one probe's fate turned a hung probe into a queue.
    /// Whatever the node answers is returned as is.</param>
    public Task<JsonNode?> CallMethod(string qualifiedMethod, JsonNode @params,
        Func<JsonNode?, bool>? validateResult = null,
        Func<JsonNode?, bool>? preferResult = null,
        CallClass callClass = CallClass.Cheap,
        (string Method, JsonNode Params, string Family)? fallback = null)
    {
        var request = Envelope(qualifiedMethod, @params);
        // A clone: the caller may pass one node as both params, and a node can
        // hang off only one envelope.
        var fallbackRequest = fallback is { } f ? Envelope(f.Method, f.Params.DeepClone()) : null;
        return Send(request, qualifiedMethod, validateResult, preferResult, callClass, fallbackRequest,
            fallback?.Family);
    }

    private JsonObject Envelope(string qualifiedMethod, JsonNode @params) => new()
    {
        ["id"] = Interlocked.Increment(ref _seq),
        ["jsonrpc"] = "2.0",
        ["method"] = qualifiedMethod,
        ["params"] = @params,
    };

    // hivemind without the method: HTTP 200, code -32602, "Assert
    // Exception:unknown method: bridge_apiget_post_v2" (verified 2026-11-12).
    // The same code and prefix carry asserts that echo params ("Post a/x does
    // not exist", "invalid tag `x`"), so the assert has to START with the
    // unknown-method text and name the method asked for; otherwise one crafted
    // permlink would mark a capable node for the whole TTL.
    private const string UnknownMethodPrefix = "Assert Exception:unknown method:";

    internal static bool IsUnknownMethod(string message, string qualifiedMethod)
    {
        if (!message.StartsWith(UnknownMethodPrefix, StringComparison.Ordinal)) return false;
        var named = message[UnknownMethodPrefix.Length..].Trim();
        var bare = qualifiedMethod[(qualifiedMethod.LastIndexOf('.') + 1)..];
        // hivemind names it `<api>_api<method>`: bridge.get_post_v2 is
        // bridge_apiget_post_v2. Some versions name it as it was asked for.
        return named.EndsWith("_api" + bare, StringComparison.Ordinal) || named == qualifiedMethod;
    }

    /// <summary>What a JSON-RPC error says about the node that sent it.</summary>
    internal enum RpcErrorKind
    {
        /// <summary>The request was answered (a post that does not exist, a bad
        /// argument): every node would say the same.</summary>
        Request,

        /// <summary>The node could not get an answer from its own backend. Sent
        /// under HTTP 200 and at once, so nothing else tells it from a healthy
        /// and very quick node.</summary>
        NodeFault,

        /// <summary>The node does not serve this API or method. Its software,
        /// not its health: it stays in place for every other method.</summary>
        NotServed,
    }

    // The texts below are fixed and start the message; request params are only
    // ever echoed after them, so a request cannot choose its own kind.

    // hived's plugin registry and its redirect to hivemind, and a gateway without
    // a route for the method.
    private static readonly string[] NotServedPrefixes =
    {
        "Assert Exception:api_itr != data._registered_apis.end(): Could not find API ",
        "Assert Exception:method_itr != api_itr->second.end(): Could not find method ",
        "Assert Exception:false: Supported by hivemind",
        "Unable to map request to endpoint",
    };

    // A gateway that could not reach or read its backend. It says so under codes
    // that otherwise mean a malformed request.
    private static readonly string[] NodeFaultPrefixes =
    {
        "Unable to parse endpoint data",
        "Unable to send request to endpoint",
        "Received an invalid response from the endpoint",
    };

    // `<exception>:` starts what hived says of a request it refused, under any
    // code: -32000 for a param of the wrong type, -32003 for a failed assert.
    private static readonly string[] RequestPrefixes =
    {
        "Assert Exception:", "Bad Cast:", "Parse Error:", "Invalid Argument:", "Out of Range:", "Key Not Found:",
    };

    internal static RpcErrorKind KindOf(RpcException e, string method)
    {
        bool Starts(string[] prefixes) =>
            prefixes.Any(p => e.Message.StartsWith(p, StringComparison.Ordinal));

        if (e.Code == -32601 || IsUnknownMethod(e.Message, method) || Starts(NotServedPrefixes)) return RpcErrorKind.NotServed;
        if (Starts(NodeFaultPrefixes)) return RpcErrorKind.NodeFault;
        if (Starts(RequestPrefixes)) return RpcErrorKind.Request;
        return e.Code switch
        {
            // Internal error, and the range reserved for errors of the server.
            -32603 or (>= -32099 and <= -32000) => RpcErrorKind.NodeFault,
            // The jussi gateway: request timeout, response timeout, bad upstream response.
            1000 or 1050 or 1100 => RpcErrorKind.NodeFault,
            _ => RpcErrorKind.Request,
        };
    }

    private bool Lacks(int nodeIndex, string family)
    {
        if (!_lacksUntil.TryGetValue((nodeIndex, family), out var until)) return false;
        if (_clock() < until) return true;
        _lacksUntil.TryRemove(new KeyValuePair<(int, string), long>((nodeIndex, family), until));
        return false;
    }

    private IEnumerable<string> UnsupportedFamilies(int nodeIndex) =>
        _lacksUntil.Keys.Where(k => k.Node == nodeIndex && Lacks(nodeIndex, k.Family))
            .Select(k => k.Family)
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToArray();

    private async Task<JsonNode?> Send(JsonObject request, string method,
        Func<JsonNode?, bool>? validateResult,
        Func<JsonNode?, bool>? preferResult,
        CallClass callClass,
        JsonObject? fallbackRequest = null,
        string? family = null)
    {
        // JsJson: a lone-surrogate username from a client token must serialize
        // (JSON.stringify semantics) instead of throwing in the writer.
        var body = JsJson.Stringify(request);
        var fallbackBody = fallbackRequest is null ? null : JsJson.Stringify(fallbackRequest);
        var fallbackMethod = fallbackRequest?["method"]!.GetValue<string>();

        Exception? lastError = null;
        JsonNode? unpreferred = null;
        var haveUnpreferred = false;
        var unpreferredCount = 0;
        // Throttling is only reported as such when it is the whole story: any
        // other failure on the way (a timeout, a 5xx, a bad body) makes it a
        // plain failure, so a caller is never told to just wait out an outage.
        var sawRateLimit = false;
        var sawOtherFailure = false;
        // Nodes this call found parked for a 429 (deferred) or saw answer 429:
        // the advised wait is how long until the first of them can serve again.
        var deferred = new List<int>();
        var throttledNodes = new HashSet<int>();

        var ordered = _health.OrderedNodeIndices(callClass);
        // A node left out of the ordering is parked for failing: part of the
        // pool is down, so this call cannot be "only throttled".
        if (ordered.Count < _nodes.Length) sawOtherFailure = true;

        // Backend failures count against their nodes once another node answered
        // this request, not before: an error that every node gives alike is about
        // the request, and must not park a pool that serves all the others.
        var answered = false;
        var faulted = new List<(int Node, double ElapsedMs, long SuccessesThen)>();
        void RecordFaults()
        {
            if (!answered) return;
            foreach (var (n, ms, then) in faulted) _health.RecordFailure(n, ms, callClass, successesThen: then);
            faulted.Clear();
        }
        void RecordAnswer(int n, double ms)
        {
            _health.RecordSuccess(n, ms, callClass);
            answered = true;
            RecordFaults();
        }

        // Every node in order, skipping the ones parked for a 429 at the moment
        // they come up (the ordering is a snapshot; another call may have parked
        // one since). Then ONE probe, to the deferred node whose park lapses
        // soonest by then: it keeps the pool recoverable when a limit lifts
        // early, while probing every parked node is the load the 429s asked us
        // to stop sending. Chosen after the pass, so a node parked mid-call (the
        // furthest from lapsing) cannot take the probe from an older park. A
        // candidate refused at probe time (down, or probed by another call
        // meanwhile) got no request, so the probe passes to the next one.
        var probeSent = false;
        IEnumerable<(int Node, bool Probe)> Sequence()
        {
            foreach (var i in ordered) yield return (i, false);
            var candidates = new List<int>(deferred);
            while (!probeSent && candidates.Count > 0)
            {
                var next = candidates.OrderBy(i => _health.RateLimitedForMs(i)).First();
                candidates.Remove(next);
                yield return (next, true);
            }
        }

        foreach (var (nodeIndex, isProbe) in Sequence())
        {
            var node = _nodes[nodeIndex];

            for (var attempt = 0; attempt < _failoverThreshold; attempt++)
            {
                // Admission is decided now, under one lock with the park check.
                var admission = _health.Admit(nodeIndex, allowRateLimitParked: isProbe);
                if (admission == NodeHealthTracker.Admission.RateLimitParked)
                {
                    sawRateLimit = true;
                    throttledNodes.Add(nodeIndex);
                    if (attempt == 0) deferred.Add(nodeIndex);
                    break;
                }
                if (admission == NodeHealthTracker.Admission.Refused)
                {
                    // Failure-parked, or a probe of it is already in flight: an
                    // outage, not throttling. No request was sent.
                    sawOtherFailure = true;
                    break;
                }
                if (isProbe) probeSent = true;
                var started = NowMs;
                // The one of the twins this node was asked last: its error names that one.
                var asked = method;
                try
                {
                    var useFallback = fallbackBody != null && Lacks(nodeIndex, family!);
                    if (useFallback) asked = fallbackMethod!;
                    JsonNode? result;
                    try
                    {
                        result = await TracedCallNode(nodeIndex, useFallback ? fallbackBody! : body, asked);
                    }
                    catch (RpcException e) when (fallbackBody != null && !useFallback && KindOf(e, method) == RpcErrorKind.NotServed)
                    {
                        // The node is up, it just predates the method: same node,
                        // older method, and remember it. Not a failure, not a failover.
                        // Two round trips against the caller's budget, but only once
                        // per (node, family) per TTL for each call that reached the
                        // node before the mark, and inside a fill the gate bounds.
                        _lacksUntil[(nodeIndex, family!)] = _clock() + UnsupportedMethodTtlMs;
                        // Rank the node on the v1 answer it will give from now on,
                        // not on the probe that does not recur within the TTL.
                        started = NowMs;
                        asked = fallbackMethod!;
                        result = await TracedCallNode(nodeIndex, fallbackBody, asked);
                    }
                    if (validateResult != null && !validateResult(result))
                    {
                        // Don't burn a same-node retry: a node serving malformed
                        // 200s keeps serving them (observed for hours at a time).
                        throw new NodeUnavailableException(
                            $"RPC node {node} returned unusable {method} result",
                            advanceImmediately: true);
                    }
                    // The node is healthy either way — record the success before
                    // deciding whether its answer is the one we wanted.
                    RecordAnswer(nodeIndex, NowMs - started);
                    if (preferResult != null && !preferResult(result))
                    {
                        // Keep the first such answer as the floor and try the next
                        // node; same-node retry would return the same thing.
                        if (!haveUnpreferred) { unpreferred = result; haveUnpreferred = true; }
                        // Bounded on purpose. Roughly an eighth of active accounts
                        // genuinely carry no metadata, and for those NO node can
                        // satisfy the preference — probing the whole pool every time
                        // would multiply RPC load on a common case to route around a
                        // rare one. One alternative is enough to get past a single
                        // metadata-stripping node, which is all this guards against.
                        if (++unpreferredCount >= MaxPreferenceProbes) return unpreferred;
                        break;
                    }
                    return result;
                }
                catch (RpcException e) when (KindOf(e, asked) is var kind && kind != RpcErrorKind.Request)
                {
                    // Kept as the call's error: when every node says so, the
                    // caller gets what the last one said.
                    lastError = e;
                    if (kind == RpcErrorKind.NodeFault)
                    {
                        sawOtherFailure = true;
                        faulted.Add((nodeIndex, NowMs - started, _health.SuccessesOf(nodeIndex)));
                        RecordFaults();
                    }
                    break; // the node would say the same again
                }
                catch (RpcException)
                {
                    // The node answered; the error is the application's. No
                    // failover (dhive semantics), and no failure mark.
                    RecordAnswer(nodeIndex, NowMs - started);
                    // ...but if we only came to this node to improve on an answer we
                    // already hold, its error belongs to the optional probe, not to
                    // the caller's request. Rethrowing here would fail a call that
                    // would have succeeded without the preference.
                    if (haveUnpreferred) return unpreferred;
                    throw;
                }
                catch (NodeUnavailableException e)
                {
                    lastError = e;
                    if (e.IsRateLimit)
                    {
                        sawRateLimit = true;
                        throttledNodes.Add(nodeIndex);
                        _health.RecordRateLimited(nodeIndex, e.RetryAfterMs);
                    }
                    else
                    {
                        sawOtherFailure = true;
                        if (_health.RecordFailure(nodeIndex, NowMs - started, callClass, e.IsTimeout))
                        {
                            break; // this failure parked the node: no same-node retry
                        }
                    }
                    if (e.AdvanceImmediately)
                    {
                        break; // don't retry a throttled/overloaded node
                    }
                }
                catch (Exception e)
                {
                    lastError = e;
                    sawOtherFailure = true;
                    if (_health.RecordFailure(nodeIndex, NowMs - started, callClass))
                    {
                        break;
                    }
                }
                finally
                {
                    _health.EndAttempt(nodeIndex);
                }
            }
        }

        // No node satisfied the preference, but one answered well-formed: that is
        // the normal outcome when the preference is genuinely unsatisfiable (an
        // account really has no metadata), so return it instead of failing.
        if (haveUnpreferred) return unpreferred;

        if (sawRateLimit && !sawOtherFailure)
        {
            // A park that lapsed during the call counts as 0: that node can serve now.
            var wait = throttledNodes.Min(i => _health.RateLimitedForMs(i));
            throw new UpstreamRateLimitedException(
                $"every RPC node is rate-limiting {method}", (int)Math.Min(int.MaxValue, wait));
        }

        // Every node exhausted: surface the last node's error (dhive throws
        // after cycling the whole list).
        throw lastError ?? new InvalidOperationException("no RPC nodes configured");
    }

    /// <summary>
    /// Every node this call could use was rate-limiting this host: each attempt
    /// answered 429, or the node was skipped while parked for an earlier 429.
    /// Distinct from a pool that is down, so a caller can back off for
    /// <see cref="RetryAfterMs"/> instead of sending the read elsewhere.
    /// </summary>
    public sealed class UpstreamRateLimitedException : Exception
    {
        /// <summary>Until the soonest of the parks lapses, at least 1.</summary>
        public int RetryAfterMs { get; }

        public UpstreamRateLimitedException(string message, int retryAfterMs) : base(message)
        {
            RetryAfterMs = Math.Max(1, retryAfterMs);
        }
    }

    /// <summary>A node is unhealthy/unreachable; try the next one. Distinct from
    /// RpcException (an error the node put into a JSON-RPC answer).</summary>
    /// <summary>
    /// The call failed because the node pool did: the last node tried timed
    /// out, was unreachable, answered an HTTP error (also one with a JSON-RPC error
    /// in it) or an unusable body. Not a fault of the caller's process (a config
    /// error, an unexpected exception).
    /// </summary>
    public static bool IsNodeFailure(Exception e) =>
        e is NodeUnavailableException or RpcException { StatusCode: not null };

    private sealed class NodeUnavailableException : Exception
    {
        public bool AdvanceImmediately { get; }
        public bool IsRateLimit { get; }
        public bool IsTimeout { get; }
        public int? RetryAfterMs { get; }
        /// <summary>The HTTP status, when the node answered with one.</summary>
        public int? StatusCode { get; init; }
        /// <summary>A 429 or 5xx's limiter headers, for the node trace.</summary>
        public string? LimitHeaders { get; init; }
        public Exception? Cause { get; private set; }

        public NodeUnavailableException(string message, bool advanceImmediately,
            bool isRateLimit = false, int? retryAfterMs = null, bool isTimeout = false) : base(message)
        {
            AdvanceImmediately = advanceImmediately;
            IsRateLimit = isRateLimit;
            RetryAfterMs = retryAfterMs;
            IsTimeout = isTimeout;
        }

        public NodeUnavailableException WithInner(Exception inner) { Cause = inner; return this; }
    }

    // Overload statuses mean "this node is throttling/failing at the edge" —
    // skip it now rather than burning a retry that will fail the same way.
    private static bool IsOverloadStatus(int status) => status is 429 or 502 or 503 or 504;

    // What a refusing node says about itself, for the trace: the status, the
    // IETF RateLimit-* and common X-RateLimit-* headers, Retry-After, and who
    // answered (Server, Via). Never throws: it must not change how the
    // failure is handled.
    private static string? LimitHeadersOf(HttpResponseMessage resp, int status)
    {
        try
        {
            var parts = resp.Headers.Concat(resp.Content.Headers)
                .Where(h => h.Key.Contains("ratelimit", StringComparison.OrdinalIgnoreCase)
                            || h.Key.Equals("Retry-After", StringComparison.OrdinalIgnoreCase)
                            || h.Key.Equals("Server", StringComparison.OrdinalIgnoreCase)
                            || h.Key.Equals("Via", StringComparison.OrdinalIgnoreCase))
                .Select(h => $"{h.Key.ToLowerInvariant()}:{string.Join(',', h.Value)}");
            return $"{status}|{string.Join(';', parts)}";
        }
        catch
        {
            return null;
        }
    }

    // Every upstream request goes through here, so the trace sees each one,
    // including failovers, same-node retries, the v1 fallback and the extra
    // requests a preference makes. The node's own error is an answer, unless it came
    // under an HTTP error status.
    private async Task<JsonNode?> TracedCallNode(int nodeIndex, string body, string method)
    {
        var sentAt = _traceClock();
        var inFlight = Interlocked.Increment(ref _inFlight[nodeIndex]);
        var started = Environment.TickCount64;
        int Elapsed() => (int)Math.Min(int.MaxValue, Environment.TickCount64 - started);
        try
        {
            var result = await CallNode(_nodes[nodeIndex], body, method);
            Trace.Record(nodeIndex, sentAt, NodeTrace.Outcome.Answered, latencyMs: Elapsed(), inFlight: inFlight);
            return result;
        }
        catch (RpcException e) when (e.StatusCode == null)
        {
            Trace.Record(nodeIndex, sentAt, NodeTrace.Outcome.Answered, latencyMs: Elapsed(), inFlight: inFlight);
            throw;
        }
        catch (RpcException e)
        {
            Trace.Record(nodeIndex, sentAt, OutcomeOf(e.StatusCode), inFlight: inFlight, headers: e.LimitHeaders);
            throw;
        }
        catch (NodeUnavailableException e)
        {
            var outcome = e.IsRateLimit ? NodeTrace.Outcome.RateLimited
                : e.IsTimeout ? NodeTrace.Outcome.Timeout
                : OutcomeOf(e.StatusCode);
            Trace.Record(nodeIndex, sentAt, outcome, e.RetryAfterMs, inFlight: inFlight, headers: e.LimitHeaders);
            throw;
        }
        catch (OperationCanceledException)
        {
            // The per-node timeout firing while the body was read: headers came,
            // the body stalled.
            Trace.Record(nodeIndex, sentAt, NodeTrace.Outcome.Timeout, inFlight: inFlight);
            throw;
        }
        catch
        {
            Trace.Record(nodeIndex, sentAt, NodeTrace.Outcome.Failed, inFlight: inFlight);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight[nodeIndex]);
        }
    }

    private static NodeTrace.Outcome OutcomeOf(int? status) =>
        status >= 500 ? NodeTrace.Outcome.ServerError : NodeTrace.Outcome.Failed;

    /// <summary>What a gateway says of itself in the body of an HTTP error: that it has
    /// no route for the method, or could not reach its backend. Null for anything else,
    /// which leaves the status to speak for the node.</summary>
    private static async Task<RpcException?> GatewayError(HttpResponseMessage resp, string method, CancellationToken ct)
    {
        try
        {
            var error = (JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) as JsonObject)?["error"] as JsonObject;
            if (JsVal.AsString(error?["message"]) is not { } message) return null;
            var status = (int)resp.StatusCode;
            var said = new RpcException(message, JsVal.AsNumber(error!["code"]))
            {
                StatusCode = status,
                LimitHeaders = LimitHeadersOf(resp, status),
            };
            return KindOf(said, method) == RpcErrorKind.Request ? null : said;
        }
        catch (Exception)
        {
            return null; // a proxy's error page, or no readable body at all
        }
    }

    private async Task<JsonNode?> CallNode(string node, string body, string method)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, node)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        using var cts = new CancellationTokenSource(_timeoutMs);
        HttpResponseMessage resp;
        try
        {
            resp = await Upstream.Http.SendAsync(req, cts.Token);
        }
        catch (OperationCanceledException e) when (cts.IsCancellationRequested)
        {
            throw new NodeUnavailableException($"RPC node {node} timed out", advanceImmediately: false, isTimeout: true).WithInner(e);
        }
        catch (HttpRequestException e)
        {
            throw new NodeUnavailableException($"RPC node {node} unreachable: {e.Message}", advanceImmediately: false).WithInner(e);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var status = (int)resp.StatusCode;
                if (status != 429 && await GatewayError(resp, method, cts.Token) is { } said) throw said;
                var retryAfter = status == 429
                    ? NodeHealthTracker.ParseRetryAfterMs(resp.Headers.TryGetValues("Retry-After", out var vals)
                        ? vals.FirstOrDefault()
                        : null)
                    : null;
                throw new NodeUnavailableException(
                    $"RPC node {node} returned {status}",
                    advanceImmediately: IsOverloadStatus(status),
                    isRateLimit: status == 429,
                    retryAfterMs: retryAfter)
                {
                    StatusCode = status,
                    LimitHeaders = LimitHeadersOf(resp, status),
                };
            }

            var text = await resp.Content.ReadAsStringAsync(cts.Token);
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(text);
            }
            catch (System.Text.Json.JsonException e)
            {
                throw new NodeUnavailableException($"RPC node {node} returned non-JSON", advanceImmediately: false).WithInner(e);
            }

            // Valid JSON that is not the JSON-RPC object every node answers with
            // ([], 5, null) is the node failing, like a body that is not JSON.
            if (parsed is not JsonObject obj)
            {
                throw new NodeUnavailableException($"RPC node {node} returned an unusable reply: not a JSON-RPC object", advanceImmediately: true);
            }

            if (obj.TryGetPropertyValue("error", out var error) && error != null)
            {
                // The node's own error, whatever its shape: a string message, or
                // the error as JSON when there is none (or it is not a string).
                var fields = error as JsonObject;
                var message = JsVal.AsString(fields?["message"]);
                throw new RpcException(message ?? error.ToJsonString(), JsVal.AsNumber(fields?["code"]));
            }

            // An object with neither an error nor a result is not an answer
            // either; read as null it would be cached as one. An explicit
            // `"result": null` is (a post that does not exist). Both malformed
            // shapes skip the same-node retry: a node serving malformed 200s
            // keeps serving them.
            if (!obj.TryGetPropertyValue("result", out var result))
            {
                throw new NodeUnavailableException($"RPC node {node} returned an unusable reply: no result", advanceImmediately: true);
            }

            return result;
        }
    }

    // ---- typed helpers matching the dhive calls the handlers make --------

    public async Task<JsonArray?> GetAccounts(IEnumerable<string?> names)
    {
        // A second node is asked for metadata the first one left out. One that does not
        // know the account (it is behind, or the account is new) has nothing to add.
        var found = false;
        return await Accounts(names, result =>
        {
            found |= HasAnyAccount(result);
            return HasAnyAccountMetadata(result) && (HasAnyAccount(result) || !found);
        });
    }

    /// <summary>
    /// The accounts, for a decision that hangs on whether one exists: "no such account"
    /// takes the word of two nodes, since one alone may be behind. Fails when only one
    /// of several could be asked. Not for account metadata, which may be missing.
    /// </summary>
    public async Task<JsonArray?> FindAccounts(IEnumerable<string?> names)
    {
        var answers = 0;
        var accounts = await Accounts(names, result =>
        {
            answers++;
            return HasAnyAccount(result);
        });
        if (!HasAnyAccount(accounts) && answers < Math.Min(2, _nodes.Length))
        {
            throw new NodeUnavailableException("only one RPC node answered that there is no such account",
                advanceImmediately: false);
        }
        return accounts;
    }

    private static bool HasAnyAccount(JsonNode? result) =>
        result is JsonArray accounts && accounts.Any(account => account is JsonObject);

    private async Task<JsonArray?> Accounts(IEnumerable<string?> names, Func<JsonNode?, bool> preferResult)
    {
        var nameArr = new JsonArray();
        foreach (var n in names)
        {
            // A null name serializes to JSON null (matches dhive: getAccounts([undefined])
            // -> params [null]). Hive's get_accounts(["null"]) is a real account (@null);
            // get_accounts([null]) is empty — so this distinction is load-bearing.
            nameArr.Add(n is null ? null : JsonValue.Create(n));
        }
        var result = await Call("condenser_api", "get_accounts", new JsonArray(nameArr),
            IsAccountArray,
            preferResult);
        return result as JsonArray;
    }

    /// <summary>
    /// A usable get_accounts result: an array whose entries are account objects or
    /// JSON null (an unknown account). A node answering with scalar entries passes a
    /// bare "is an array" check but yields nothing readable downstream — metadata
    /// reads off it come back empty, which silently blanks portfolio token
    /// visibility exactly like a metadata-stripping node. Treat it as node failure.
    /// </summary>
    internal static bool IsAccountArray(JsonNode? result)
    {
        if (result is not JsonArray accounts) return false;

        foreach (var account in accounts)
        {
            if (account is not null and not JsonObject) return false;
        }

        return true;
    }

    /// <summary>
    /// True when at least one returned account carries a non-empty
    /// posting_json_metadata. Nodes that strip account metadata answer with a
    /// well-formed array whose entries have it blank; portfolio token visibility
    /// is derived from that field, so such an answer silently reads as "this user
    /// enabled nothing". Soft preference, not a health signal: an account that
    /// genuinely has no metadata produces the same shape, and after every node
    /// declines the caller still gets the response.
    /// </summary>
    internal static bool HasAnyAccountMetadata(JsonNode? result)
    {
        if (result is not JsonArray accounts || accounts.Count == 0) return true;

        var sawAccount = false;
        foreach (var account in accounts)
        {
            if (account is not JsonObject) continue;
            sawAccount = true;
            var meta = JsVal.AsString(JsVal.Prop(account, "posting_json_metadata"));
            if (!string.IsNullOrEmpty(meta)) return true;
        }

        // An all-null array (unknown account) has nothing to prefer either way.
        return !sawAccount;
    }

    public Task<JsonNode?> GetDynamicGlobalProperties() =>
        Call("condenser_api", "get_dynamic_global_properties", new JsonArray(),
            r => r is JsonObject);
}

/// <summary>
/// The shared RPC client. The Node service built two dhive Clients
/// (private-api.ts and hive-explorer.ts, the latter with hapi.ecency.com
/// first) — that node has since been decommissioned, so both collapse into
/// one client with a single shared health state.
/// </summary>
public static class HiveClients
{
    // techcoderx.com and hiveapi.actifit.io were out of the pool until 2026-11:
    // both served accounts with posting_json_metadata stripped (balances
    // correct, metadata empty). They were fast, so the latency EWMA ranked them
    // first and the portfolio engine/chain layers came back empty for everyone.
    // Re-checked 2026-11-19: metadata identical to api.hive.blog for 113
    // accounts, 32 carrying wallet tokens, so they are back, listed last. A
    // wider pool spreads this host's per-IP request rate. GetAccounts (wallet
    // and portfolio reads) still prefers a node that serves metadata; the SSR
    // read-through cache does not, so a regression would show as blank profile
    // metadata on rendered pages too. If either symptom appears, compare
    // condenser_api.get_accounts on these two against api.hive.blog first.
    // hive-api.arcange.eu and hive-api.3speak.tv are absent for the same reason
    // as each other: neither completes a TCP connect from any host this service
    // runs on (SYN, no answer, on 443 and on 80), so every attempt cost the full
    // per-node timeout and, in bursts, took every in-flight fill with it. A node
    // that answers nothing is worse for the pool than a slow one, because the
    // health tracker learns latency from answers and has none to learn from: it
    // parks after three consecutive failures, the park lapses, it is probed
    // again. While unparked it sits in config order, which is where any
    // unproven latency profile starts.
    public static readonly IReadOnlyList<string> DefaultNodes = new[]
    {
        "https://api.hive.blog",
        "https://api.deathwing.me",
        "https://rpc.mahdiyari.info",
        "https://api.openhive.network",
        "https://api.syncad.com",
        "https://api.c0ff33a.uk",
        "https://techcoderx.com",
        "https://hiveapi.actifit.io",
    };

    public static readonly HiveRpcClient Default = new(DefaultNodes.ToArray());
}
