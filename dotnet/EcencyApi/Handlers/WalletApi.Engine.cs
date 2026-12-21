using System.Text.Json.Nodes;
using EcencyApi.Infrastructure;
using EcencyApi.Models;

namespace EcencyApi.Handlers;

/// <summary>
/// Port of wallet-api.ts lines 1748-2165: the engine passthrough routes, the
/// portfolio data fetchers, and the portfolio / portfolioV2 orchestration
/// (fail-fast leg timeouts, partial-degrade on error). The original module's
/// random-pick engine node rotation was replaced with EngineRpcClient's
/// health-aware failover — the random retry intermittently landed on dead
/// nodes twice and blanked engine data.
/// </summary>
public static partial class WalletApi
{
    private const string BaseSpkUrl = "https://spk.good-karma.xyz";
    private const string EngineRewardsUrl = "https://scot-api.hive-engine.com/";
    private const string EngineChartUrl = "https://info-api.tribaldex.com/market/ohlcv";

    private static readonly KeyValuePair<string, string>[] EngineHeaders =
    {
        new("Content-type", "application/json"),
        new("User-Agent", "Ecency"),
    };

    // Ordered by observed reliability (health-meter snapshot at last review);
    // the tracker's latency EWMA reorders at runtime, config order is the
    // cold-start order and tiebreak.
    private static readonly EngineRpcClient EngineClient = new(new[]
    {
        "https://enginerpc.com",
        "https://api.hive-engine.com/rpc",
        "https://herpc.actifit.io",
        "https://he.c0ff33a.uk",
        "https://v6-he.atexoras.com:2083",
        "https://api2.hive-engine.com/rpc",
        "https://herpc.kanibot.com",
        "https://herpc.dtools.dev",
    }, EngineHeaders);

    private static readonly EngineRpcClient EngineHistoryClient = new(new[]
    {
        "https://history.hive-engine.com",
        "https://v6-he.atexoras.com:8443",
    }, EngineHeaders);

    // ---- routes ----------------------------------------------------------

    public static async Task Eapi(HttpContext ctx)
    {
        var data = await ctx.ReadBody();
        await Upstream.Pipe(EngineClient.ContractsRaw(data), ctx);
    }

    public static async Task Erewardapi(HttpContext ctx)
    {
        var username = ctx.Request.RouteValues["username"]?.ToString() ?? "";
        var query = QueryOf(ctx);
        await Upstream.Pipe(EngineRewardsRequest(username, query), ctx);
    }

    public static async Task Echartapi(HttpContext ctx)
    {
        var query = QueryOf(ctx);
        await Upstream.Pipe(
            Upstream.BaseApiRequest(EngineChartUrl, HttpMethod.Get, EngineHeaders, null, query, 30000), ctx);
    }

    public static async Task EngineAccountHistory(HttpContext ctx)
    {
        var query = QueryOf(ctx);
        // Per-attempt timeout keeps the original 30s envelope; a dead node
        // fails fast (DNS/refused/5xx) so the second node still answers well
        // within what callers already waited for.
        await Upstream.Pipe(
            EngineHistoryClient.GetRaw("/accountHistory", query, 15000, maxAttempts: 2), ctx);
    }

    private static List<KeyValuePair<string, string?>> QueryOf(HttpContext ctx)
    {
        // Express req.query -> axios params. Single-valued forwarding; duplicate
        // query keys (rare for these endpoints) take the first value.
        var list = new List<KeyValuePair<string, string?>>();
        foreach (var kv in ctx.Request.Query)
        {
            list.Add(new KeyValuePair<string, string?>(kv.Key, kv.Value.Count > 0 ? kv.Value[0] : ""));
        }
        return list;
    }

    // ---- raw engine calls ------------------------------------------------

    private static Task<UpstreamResponse> EngineRewardsRequest(string username, IEnumerable<KeyValuePair<string, string?>> query)
    {
        var url = $"{EngineRewardsUrl}/@{Uri.EscapeDataString(username)}";
        return Upstream.BaseApiRequest(url, HttpMethod.Get, EngineHeaders, null, query, 30000);
    }

    private static JsonObject EngineFindPayload(string contract, string table, JsonObject query) => new()
    {
        ["jsonrpc"] = HiveEngine.JsonRpc2,
        ["method"] = HiveEngine.MethodFind,
        ["params"] = new JsonObject
        {
            ["contract"] = contract,
            ["table"] = table,
            ["query"] = query,
        },
        ["id"] = HiveEngine.IdOne,
    };

    public static Task<JsonArray> FetchEngineBalances(string account) =>
        EngineClient.Find(EngineFindPayload(HiveEngine.ContractTokens, HiveEngine.TableBalances,
            new JsonObject { ["account"] = account }));

    public static Task<JsonArray> FetchEngineTokens(List<string> tokens) =>
        EngineClient.Find(EngineFindPayload(HiveEngine.ContractTokens, HiveEngine.TableTokens,
            new JsonObject { ["symbol"] = new JsonObject { ["$in"] = ToJsonArray(tokens) } }));

    public static Task<JsonArray> FetchEngineMetrics(List<string> tokens) =>
        EngineClient.Find(EngineFindPayload(HiveEngine.ContractMarket, HiveEngine.TableMetrics,
            new JsonObject { ["symbol"] = new JsonObject { ["$in"] = ToJsonArray(tokens) } }));

    public static async Task<JsonArray> FetchEngineRewards(string username)
    {
        try
        {
            var response = await EngineRewardsRequest(username,
                new[] { new KeyValuePair<string, string?>("hive", "1") });

            // A non-object body (unparseable, or valid JSON that isn't an object) means a
            // degraded upstream: keep throwing so the catch below logs it.
            if (response.Json is not JsonObject obj)
                throw new Exception("Unexpected rewards payload");

            // An empty object is NOT a failure — it is what the upstream returns for an
            // account with no Hive-Engine activity, which is the common case. It falls
            // through the loop below to the same empty result the catch used to produce,
            // minus an error log on every such request.
            var filtered = new JsonArray();
            foreach (var raw in obj.Select(kv => kv.Value))
            {
                var converted = HiveEngine.ConvertRewardsStatus(raw);
                var pendingToken = JsVal.AsNumber(converted["pendingToken"]);
                if (pendingToken is > 0) filtered.Add(converted);
            }
            return filtered;
        }
        catch (Exception err)
        {
            Console.WriteLine($"failed to get unclaimed engine rewards {err.Message}");
            return new JsonArray();
        }
    }

    /// <summary>
    /// Degrades an enrichment leg to an empty result instead of failing the caller.
    /// The engine layer must survive losing decoration; only the balances leg is
    /// load-bearing.
    ///
    /// Bounded as well as caught: a stalling upstream is the more common outage,
    /// and EngineRpcClient.Find walks the whole node pool at 2s per attempt, which
    /// far outlasts the engine leg's budget. Catching exceptions alone would leave
    /// Task.WhenAll pending until the caller's own timeout fired and returned an
    /// empty layer — discarding the balances this exists to preserve.
    /// </summary>
    internal static Task<JsonArray> Optional(Task<JsonArray> task, string label, int timeoutMs) =>
        WithTimeout(Observed(task, label), timeoutMs, new JsonArray());

    /// Never faults, so timing it out cannot leave an unobserved exception behind.
    /// Logged once so a persistent upstream outage is still visible.
    private static async Task<JsonArray> Observed(Task<JsonArray> task, string label)
    {
        try { return await task; }
        catch (Exception err)
        {
            Console.WriteLine($"failed to get {label} {err.Message}");
            return new JsonArray();
        }
    }

    private static async Task<JsonArray> FetchEngineTokensWithBalance(string username)
    {
        try
        {
            var balances = await FetchEngineBalances(username);

            var symbols = balances.Select(b => JsVal.AsString(JsVal.Prop(b, "symbol")) ?? JsVal.ToJsString(JsVal.Prop(b, "symbol")))
                .Where(s => s != null).Select(s => s!).ToList();

            // Balances are the only required leg: they are the user's actual
            // holdings. Tokens (name/precision/icon) and metrics (market price,
            // used for fiat valuation) are enrichment — ConvertEngineToken already
            // null-tolerates both. Letting either failure propagate would hit the
            // catch below and blank the whole layer, so a metrics outage would look
            // identical to a total Hive-Engine outage: no tokens in the wallet at
            // all. Degrade to unpriced balances instead of showing nothing.
            var tokensTask = Optional(FetchEngineTokens(symbols), "engine tokens", EngineEnrichmentTimeoutMs);
            var metricsTask = Optional(FetchEngineMetrics(symbols), "engine metrics", EngineEnrichmentTimeoutMs);
            // The rewards upstream allows 30s, but this whole fetch must fit
            // the portfolioV2 engine leg budget (4.5s) — a slow rewards call
            // would otherwise blank the entire engine layer. Rewards are
            // decoration (pendingToken badges); degrade to none instead.
            var unclaimedTask = WithTimeout(FetchEngineRewards(username), EngineRewardsTimeoutMs, new JsonArray());
            await Task.WhenAll(tokensTask, metricsTask, unclaimedTask);
            var tokens = tokensTask.Result;
            var metrics = metricsTask.Result;
            var unclaimed = unclaimedTask.Result;

            var output = new JsonArray();
            foreach (var balance in balances)
            {
                var sym = JsVal.Prop(balance, "symbol");
                var symStr = JsVal.ToJsString(sym);
                var token = tokens.FirstOrDefault(t => JsVal.ToJsString(JsVal.Prop(t, "symbol")) == symStr);
                var metric = metrics.FirstOrDefault(t => JsVal.ToJsString(JsVal.Prop(t, "symbol")) == symStr);
                var pending = unclaimed.FirstOrDefault(t => JsVal.ToJsString(JsVal.Prop(t, "symbol")) == symStr);
                var converted = HiveEngine.ConvertEngineToken(
                    balance?.DeepClone(), token?.DeepClone(), metric?.DeepClone(), pending?.DeepClone());
                output.Add(converted);
            }
            return output;
        }
        catch (Exception err)
        {
            Console.WriteLine($"Engine data fetch failed {err.Message}");
            return new JsonArray();
        }
    }

    private static async Task<JsonNode?> FetchSpkData(string username)
    {
        try
        {
            var url = $"{BaseSpkUrl}/@{Uri.EscapeDataString(username)}";
            var response = await Upstream.BaseApiRequest(url, HttpMethod.Get, null, null, null, 30000);
            var data = DataOf(response);
            if (!JsJson.IsTruthy(data)) throw new Exception("Invalid spk data");
            return data;
        }
        catch (Exception err)
        {
            Console.WriteLine($"Spk data fetch failed {err.Message}");
            return null;
        }
    }

    private static async Task<JsonNode?> ApiRequestData(UpstreamPath endpoint)
    {
        var resp = await ApiClient.ApiRequest(endpoint, HttpMethod.Get);
        if (resp.Status == 400) throw new Exception("failed to get data");
        var data = DataOf(resp);
        if (!JsJson.IsTruthy(data)) throw new Exception("failed to get data");
        return data;
    }

    // axios response.data: parsed JSON when present, else the raw string body.
    private static JsonNode? DataOf(UpstreamResponse r) =>
        r.Json ?? (r.RawText != null ? JsonValue.Create(r.RawText) : null);

    private static JsonArray ToJsonArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (var i in items) arr.Add(i);
        return arr;
    }

    // ---- portfolio (v1) --------------------------------------------------

    public static async Task Portfolio(HttpContext ctx)
    {
        try
        {
            var body = await ctx.ReadBody();
            // JS `const {username} = req.body`: getAccount receives the raw value
            // (undefined/null -> RPC [null] -> empty), while `users/${username}`
            // uses String() coercion (undefined -> "undefined", null -> "null").
            var usernameNode = body.Field("username");
            var usernameForAccount = JsVal.AsString(usernameNode); // null when missing/non-string
            var usernameForPath = body.ContainsKey("username") ? JsVal.ToJsString(usernameNode) : "undefined";

            var globalPropsTask = HiveExplorer.FetchGlobalProps();
            var accountTask = HiveExplorer.GetAccount(usernameForAccount);
            var marketTask = ApiRequestData($"market-data/latest");
            var pointsTask = ApiRequestData($"users/{usernameForPath}");
            var engineTask = FetchEngineTokensWithBalance(usernameForPath);
            var spkTask = FetchSpkData(usernameForPath);

            // Promise.all rejects on first failure; mirror by awaiting each and
            // surfacing the first exception's message as a 500.
            await Task.WhenAll(globalPropsTask, accountTask, marketTask, pointsTask, engineTask, spkTask)
                .ContinueWith(_ => { }); // swallow aggregate; we inspect individually below

            foreach (var t in new Task[] { globalPropsTask, accountTask, marketTask, pointsTask, engineTask, spkTask })
            {
                if (t.IsFaulted) throw t.Exception!.InnerExceptions[0];
            }

            var responses = new (string Key, JsonNode? Value)[]
            {
                ("globalProps", GlobalPropsJson(globalPropsTask.Result)),
                ("marketData", marketTask.Result),
                ("accountData", accountTask.Result),
                ("pointsData", pointsTask.Result),
                ("engineData", engineTask.Result),
                ("spkData", spkTask.Result),
            };

            var respObj = new JsonObject();
            foreach (var (key, value) in responses)
            {
                if (JsJson.IsTruthy(value)) respObj[key] = value!.DeepClone();
            }

            await ctx.SendJson(200, respObj);
        }
        catch (Exception err)
        {
            Console.WriteLine($"failed to compile portfolio {err.Message}");
            await ctx.SendText(500, err.Message);
        }
    }

    private static JsonObject GlobalPropsJson(HiveExplorer.GlobalProps g) => new()
    {
        ["hivePerMVests"] = g.HivePerMVests,
        ["hbdApr"] = g.HbdApr,
        ["hpApr"] = g.HpApr,
    };

    // ---- portfolioV2 -----------------------------------------------------

    private const int FastLegTimeout = 3000;
    private const int SlowLegTimeout = 4500;
    private const int EngineRewardsTimeoutMs = 2000;
    // Same budget as rewards: balances must complete first, then the enrichment
    // legs run concurrently, and the whole engine fetch has to fit SlowLegTimeout.
    private const int EngineEnrichmentTimeoutMs = 2000;

    private static async Task<T> WithTimeout<T>(Task<T> task, int ms, T fallback)
    {
        var timeout = Task.Delay(ms);
        var completed = await Task.WhenAny(task, timeout);
        if (completed != task) return fallback;
        try { return await task; }
        catch { return fallback; }
    }

    public static async Task PortfolioV2(HttpContext ctx)
    {
        var body = await ctx.ReadBody();
        var usernameNode = body.Field("username");
        var username = JsVal.AsString(usernameNode);

        if (string.IsNullOrEmpty(username))
        {
            await ctx.SendText(400, "Missing username");
            return;
        }

        var normalizedCurrency = NormalizeCurrency(body.Field("currency"));
        var onlyEnabledFlag = ParseBoolean(body.Field("onlyEnabled"));

        try
        {
            var globalPropsPromise = HiveExplorer.FetchGlobalProps();
            var accountPromise = HiveExplorer.GetAccount(username);
            var marketPromise = normalizedCurrency == "usd"
                ? ApiRequestData($"market-data/latest")
                : ApiRequestData($"market-data/latest?currency={normalizedCurrency}");
            var pointsPromise = ApiRequestData($"users/{username}");
            var enginePromise = FetchEngineTokensWithBalance(username);

            // Phase 1 — fast Hive/internal legs.
            var globalPropsT = WithTimeout(WrapNullable(globalPropsPromise), FastLegTimeout, (HiveExplorer.GlobalProps?)null);
            var accountT = WithTimeout(WrapNullable(accountPromise), FastLegTimeout, (JsonNode?)null);
            var marketT = WithTimeout(marketPromise, FastLegTimeout, (JsonNode?)null);
            var pointsT = WithTimeout(pointsPromise, FastLegTimeout, (JsonNode?)null);
            await Task.WhenAll(globalPropsT, accountT, marketT, pointsT);
            var globalProps = globalPropsT.Result;
            var accountData = accountT.Result;
            var marketData = marketT.Result;
            var pointsData = pointsT.Result;

            var hivePrice = GetTokenPrice(marketData, "hive", normalizedCurrency);

            var wallets = new List<JsonObject>();
            wallets.AddRange(BuildPointsLayer(pointsData, marketData, normalizedCurrency));
            wallets.AddRange(BuildHiveLayer(accountData, globalProps, marketData, normalizedCurrency));

            var engineOnlyEnabled = onlyEnabledFlag == true;
            var engineAllowed = onlyEnabledFlag == true ? ExtractEnabledEngineTokenSymbols(accountData) : null;
            bool? chainOnlyEnabled = onlyEnabledFlag; // undefined -> null -> buildChainLayer with no options

            // Phase 2 — slow external layers in parallel, each fail-fast.
            var engineT = WithTimeout(enginePromise, SlowLegTimeout, new JsonArray());
            var chainT = WithTimeout(
                BuildChainLayer(accountData, marketData, normalizedCurrency, chainOnlyEnabled),
                SlowLegTimeout, new List<JsonObject>());
            await Task.WhenAll(engineT, chainT);
            var engineData = engineT.Result;
            var chainWallets = chainT.Result;

            wallets.AddRange(BuildEngineLayer(engineData, marketData, normalizedCurrency, hivePrice, engineOnlyEnabled, engineAllowed));
            wallets.AddRange(chainWallets);

            var filteredWallets = new JsonArray();
            foreach (var item in wallets)
            {
                var bal = JsVal.AsNumber(item["balance"]);
                if (bal.HasValue) filteredWallets.Add(item.DeepClone());
            }

            await ctx.SendJson(200, new JsonObject
            {
                ["username"] = username,
                ["currency"] = normalizedCurrency.ToUpperInvariant(),
                ["wallets"] = filteredWallets,
            });
        }
        catch (Exception err)
        {
            Console.WriteLine($"failed to compile portfolio v2 {err.Message}");
            var message = !string.IsNullOrEmpty(err.Message) ? err.Message : "Failed to compile portfolio";
            await ctx.SendText(500, message);
        }
    }

    private static async Task<T?> WrapNullable<T>(Task<T> task) where T : class => await task;
    private static async Task<HiveExplorer.GlobalProps?> WrapNullable(Task<HiveExplorer.GlobalProps> task) => await task;
}
