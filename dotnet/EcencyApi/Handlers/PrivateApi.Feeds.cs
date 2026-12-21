using System.Text;
using System.Text.Json.Nodes;
using EcencyApi.Infrastructure;
using Microsoft.Extensions.Primitives;

namespace EcencyApi.Handlers;

/// <summary>
/// Port of src/server/handlers/private-api.ts — leaderboard, referrals,
/// curation, promoted entries, comment history, waves endpoints, points and
/// quests (the read-only private-API pass-through group).
/// </summary>
public static partial class PrivateApi
{
    public static async Task Leaderboard(HttpContext ctx)
    {
        // :duration(day|week|month) — the regex constraint lives in the route table.
        var duration = ctx.Request.RouteValues["duration"]?.ToString();
        await Upstream.Pipe(ApiClient.ApiRequest($"leaderboard?duration={duration}", HttpMethod.Get), ctx);
    }

    public static async Task Referrals(HttpContext ctx)
    {
        var username = ctx.Request.RouteValues["username"]?.ToString();
        var maxId = ctx.Request.Query["max_id"];

        // JS `if (max_id)`: absent or single empty string is falsy; an array
        // (duplicate params) is truthy and interpolates comma-joined.
        var hasMaxId = maxId.Count > 1 || (maxId.Count == 1 && !string.IsNullOrEmpty(maxId[0]));

        await Upstream.Pipe(
            hasMaxId
                ? ApiClient.ApiRequest($"referrals/{username}?size=20&max_id={maxId}", HttpMethod.Get)
                : ApiClient.ApiRequest($"referrals/{username}?size=20", HttpMethod.Get),
            ctx);
    }

    public static async Task ReferralsStats(HttpContext ctx)
    {
        var username = ctx.Request.RouteValues["username"]?.ToString();
        await Upstream.Pipe(ApiClient.ApiRequest($"referrals/{username}/stats", HttpMethod.Get), ctx);
    }

    public static async Task Curation(HttpContext ctx)
    {
        var duration = ctx.Request.RouteValues["duration"]?.ToString();
        await Upstream.Pipe(ApiClient.ApiRequest($"curation?duration={duration}", HttpMethod.Get), ctx);
    }

    public static async Task PromotedEntries(HttpContext ctx)
    {
        // const { limit = '200', short_content = '0' } = req.query;
        // Destructuring defaults only apply when the key is ABSENT — a present
        // empty string stays "" and parseInt("") is NaN, exactly like Node.
        var limitSv = ctx.Request.Query["limit"];
        var shortSv = ctx.Request.Query["short_content"];
        var limitStr = limitSv.Count == 0 ? "200" : limitSv.ToString();
        var shortStr = shortSv.Count == 0 ? "0" : shortSv.ToString();

        var limitNum = FeedsParseInt(limitStr);
        var shortNum = FeedsParseInt(shortStr);

        // GetPromotedEntries takes ints; JS forwards NaN / out-of-int-range
        // doubles verbatim to the upstream. Map NaN -> 0 and clamp (parity gap
        // only for degenerate inputs; see port notes).
        var limit = double.IsNaN(limitNum) ? 0 : (int)Math.Clamp(limitNum, int.MinValue, int.MaxValue);
        var shortContent = double.IsNaN(shortNum) ? 0 : (int)Math.Clamp(shortNum, int.MinValue, int.MaxValue);

        var posts = await ApiClient.GetPromotedEntries(limit, shortContent);

        // Promoted entries are served from here, not from the waves indexer, so
        // the moderation mute list has to be applied on this path too. A muted
        // account buying a promoted slot would otherwise land in the most
        // prominent position in the feed. Filtered after the cache read rather
        // than before it, so a new mute takes effect on the mute list's own
        // refresh instead of waiting out the promoted cache.
        posts = ModerationMutes.FilterMutedAuthors(posts, await ModerationMutes.Get());

        // Same reasoning for the image check: the waves indexer leaves a wave with
        // a detected explicit picture out of every feed it serves, and a promoted
        // slot must not be the way back in. Clients cannot do this themselves, a
        // promoted entry comes from the chain and carries no verdict.
        posts = WaveNsfw.FilterFlagged(posts, await WaveNsfw.GetFlagged(posts));

        await ctx.SendJson(200, posts);
    }

    public static async Task CommentHistory(HttpContext ctx)
    {
        var body = await ctx.ReadBody();
        var author = FeedsBodyInterp(body, "author");
        var permlink = FeedsBodyInterp(body, "permlink");

        // onlyMeta === '1' — strict equality: only the string "1" qualifies.
        await Upstream.Pipe(
            body.Str("onlyMeta") == "1"
                ? ApiClient.ApiRequest($"comment-history/{author}/{permlink}?only_meta=1", HttpMethod.Get)
                : ApiClient.ApiRequest($"comment-history/{author}/{permlink}", HttpMethod.Get),
            ctx);
    }

    public static async Task WavesTags(HttpContext ctx)
    {
        var container = FeedsQueryInterp(ctx.Request.Query["container"]);
        var tag = FeedsQueryInterp(ctx.Request.Query["tag"]);
        var u = $"waves/tags?container={container}&tag={tag}";
        await Upstream.Pipe(ApiClient.ApiRequest(u, HttpMethod.Get), ctx);
    }

    public static async Task WavesAccount(HttpContext ctx)
    {
        var container = FeedsQueryInterp(ctx.Request.Query["container"]);
        var username = FeedsQueryInterp(ctx.Request.Query["username"]);
        var u = $"waves/account?container={container}&username={username}";
        await Upstream.Pipe(ApiClient.ApiRequest(u, HttpMethod.Get), ctx);
    }

    public static async Task WavesFollowing(HttpContext ctx)
    {
        var container = FeedsQueryInterp(ctx.Request.Query["container"]);
        var username = FeedsQueryInterp(ctx.Request.Query["username"]);
        var u = $"waves/following?container={container}&username={username}";
        await Upstream.Pipe(ApiClient.ApiRequest(u, HttpMethod.Get), ctx);
    }

    public static async Task WavesTrendingTags(HttpContext ctx)
    {
        var q = ctx.Request.Query;
        var parts = new List<string>();

        // container is optional: omit it for combined trending tags across all
        // containers (do not forward a literal "undefined").
        FeedsSetSingle(parts, "container", q["container"]);
        FeedsSetSingle(parts, "hours", q["hours"]);
        FeedsSetSingle(parts, "days", q["days"]);

        var u = $"waves/trending/tags?{string.Join("&", parts)}";
        await Upstream.Pipe(ApiClient.ApiRequest(u, HttpMethod.Get), ctx);
    }

    public static async Task WavesTrendingAuthors(HttpContext ctx)
    {
        var container = FeedsQueryInterp(ctx.Request.Query["container"]);
        var u = $"waves/trending/authors?container={container}";
        await Upstream.Pipe(ApiClient.ApiRequest(u, HttpMethod.Get), ctx);
    }

    public static async Task WavesFeed(HttpContext ctx)
    {
        var q = ctx.Request.Query;
        var parts = new List<string>();

        // These are single-value; ignore array input (duplicate params) so a
        // String([...]) never forwards a comma-joined value to the backend.
        FeedsSetSingle(parts, "limit", q["limit"]);
        FeedsSetSingle(parts, "cursor", q["cursor"]);
        FeedsSetSingle(parts, "tag", q["tag"]);
        FeedsSetSingle(parts, "following", q["following"]);
        FeedsSetSingle(parts, "author", q["author"]);
        FeedsSetSingle(parts, "observer", q["observer"]);

        // container is optional and repeatable (omit for the full combined feed).
        FeedsAppendRepeatable(parts, "container", q["container"]);

        var u = $"waves/feed?{string.Join("&", parts)}";
        await Upstream.Pipe(ApiClient.ApiRequest(u, HttpMethod.Get), ctx);
    }

    /// <summary>
    /// GET /private-api/waves/nsfw?author=&amp;permlink= : did the image check find
    /// this wave explicit? For the wave page opened by a link, which loads the
    /// wave from the chain and so has no feed row to read the verdict from.
    /// Answers the indexer's `{"flagged": [...]}`, empty when it is not flagged.
    /// </summary>
    public static async Task WavesNsfw(HttpContext ctx)
    {
        var q = ctx.Request.Query;
        var author = q["author"];
        var permlink = q["permlink"];
        if (author.Count != 1 || permlink.Count != 1
            || string.IsNullOrEmpty(author[0]) || string.IsNullOrEmpty(permlink[0]))
        {
            await ctx.SendJson(400, new JsonObject { ["error"] = "author and permlink required" });
            return;
        }

        var u = WaveNsfw.Endpoint(new[] { author[0]!.TrimStart('@') + "/" + permlink[0] });
        await Upstream.Pipe(ApiClient.ApiRequest(u, HttpMethod.Get), ctx);
    }

    public static async Task WavesShorts(HttpContext ctx)
    {
        var q = ctx.Request.Query;
        var parts = new List<string>();

        // Single-value params; ignore array (duplicate) input as wavesFeed does.
        FeedsSetSingle(parts, "limit", q["limit"]);
        FeedsSetSingle(parts, "cursor", q["cursor"]);
        FeedsSetSingle(parts, "tag", q["tag"]);
        FeedsSetSingle(parts, "author", q["author"]);
        FeedsSetSingle(parts, "observer", q["observer"]);

        // container is optional and repeatable (omit for the full combined shorts feed).
        FeedsAppendRepeatable(parts, "container", q["container"]);

        var u = $"waves/shorts?{string.Join("&", parts)}";
        await Upstream.Pipe(ApiClient.ApiRequest(u, HttpMethod.Get), ctx);
    }

    public static async Task Points(HttpContext ctx)
    {
        var body = await ctx.ReadBody();
        var username = FeedsBodyInterp(body, "username");
        await Upstream.Pipe(ApiClient.ApiRequest($"users/{username}", HttpMethod.Get), ctx);
    }

    public static async Task PointList(HttpContext ctx)
    {
        var body = await ctx.ReadBody();
        var username = FeedsBodyInterp(body, "username");

        await Upstream.Pipe(
            JsJson.IsTruthy(body.Field("type"))
                ? ApiClient.ApiRequest(
                    $"users/{username}/points?size=50&type={FeedsBodyInterp(body, "type")}", HttpMethod.Get)
                : ApiClient.ApiRequest($"users/{username}/points?size=50", HttpMethod.Get),
            ctx);
    }

    public static async Task Quests(HttpContext ctx)
    {
        var body = await ctx.ReadBody();
        var username = FeedsBodyInterp(body, "username");
        await Upstream.Pipe(ApiClient.ApiRequest($"users/{username}/quests", HttpMethod.Get), ctx);
    }

    // ---------------------------------------------------------------------
    // Helpers replicating Express/JS query and template-literal semantics.
    // ---------------------------------------------------------------------

    /// <summary>
    /// Template-literal interpolation of a req.query value: absent key
    /// interpolates as the literal "undefined"; duplicate params (an array in
    /// qs) interpolate comma-joined, which StringValues.ToString() matches.
    /// </summary>
    private static string FeedsQueryInterp(StringValues sv) =>
        sv.Count == 0 ? "undefined" : sv.ToString();

    /// <summary>
    /// URLSearchParams `if (v &amp;&amp; !Array.isArray(v)) params.set(key, String(v))`:
    /// forward only a single, truthy (non-empty) value.
    /// </summary>
    private static void FeedsSetSingle(List<string> parts, string key, StringValues sv)
    {
        if (sv.Count == 1 && !string.IsNullOrEmpty(sv[0]))
        {
            parts.Add($"{FeedsFormUrlEncode(key)}={FeedsFormUrlEncode(sv[0]!)}");
        }
    }

    /// <summary>
    /// Repeatable param: an array appends every element (no truthiness filter,
    /// matching the TS forEach), a single truthy value appends once, absent or
    /// single-empty appends nothing.
    /// </summary>
    private static void FeedsAppendRepeatable(List<string> parts, string key, StringValues sv)
    {
        if (sv.Count > 1)
        {
            foreach (var v in sv)
            {
                parts.Add($"{FeedsFormUrlEncode(key)}={FeedsFormUrlEncode(v ?? "")}");
            }
        }
        else if (sv.Count == 1 && !string.IsNullOrEmpty(sv[0]))
        {
            parts.Add($"{FeedsFormUrlEncode(key)}={FeedsFormUrlEncode(sv[0]!)}");
        }
    }

    /// <summary>
    /// WHATWG application/x-www-form-urlencoded serializer, byte-exact with
    /// URLSearchParams.toString(): keep [A-Za-z0-9*-._], space -> '+',
    /// everything else percent-encoded (uppercase hex) over UTF-8 bytes.
    /// </summary>
    private static string FeedsFormUrlEncode(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (b == 0x20)
            {
                sb.Append('+');
            }
            else if ((b >= '0' && b <= '9') || (b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z')
                     || b == '*' || b == '-' || b == '.' || b == '_')
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2"));
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Template-literal interpolation of a destructured req.body field:
    /// absent -> "undefined", null -> "null", JS String() conversion otherwise.
    /// </summary>
    private static string FeedsBodyInterp(JsonObject body, string key) =>
        body.TryGetPropertyValue(key, out var node) ? FeedsJsToString(node) : "undefined";

    private static string FeedsJsToString(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return "null";
            case JsonObject:
                return "[object Object]";
            case JsonArray arr:
                // Array.prototype.toString: elements joined with ",",
                // null/undefined elements become "".
                return string.Join(",", arr.Select(e => e switch
                {
                    null => "",
                    JsonObject => "[object Object]",
                    _ => FeedsJsToString(e),
                }));
            case JsonValue v when JsVal.TryGetStringLenient(v, out var s):
                return s;
            case JsonValue v when v.TryGetValue<bool>(out var b):
                return b ? "true" : "false";
            default:
                // JSON numbers: JSON.stringify(n) equals String(n) for finite numbers.
                return JsJson.Stringify(node);
        }
    }

    /// <summary>
    /// JS parseInt(str) semantics (radix unspecified): skip leading whitespace,
    /// optional sign, optional 0x/0X hex prefix, take leading digits; NaN when
    /// no digits were consumed. Returns double so NaN is representable.
    /// </summary>
    private static double FeedsParseInt(string s)
    {
        var i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i]))
        {
            i++;
        }

        var sign = 1.0;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            if (s[i] == '-')
            {
                sign = -1.0;
            }
            i++;
        }

        var radix = 10;
        if (i + 1 < s.Length && s[i] == '0' && (s[i + 1] == 'x' || s[i + 1] == 'X'))
        {
            radix = 16;
            i += 2;
        }

        var value = 0.0;
        var any = false;
        while (i < s.Length)
        {
            var c = s[i];
            int d;
            if (c >= '0' && c <= '9')
            {
                d = c - '0';
            }
            else if (radix == 16 && c >= 'a' && c <= 'f')
            {
                d = c - 'a' + 10;
            }
            else if (radix == 16 && c >= 'A' && c <= 'F')
            {
                d = c - 'A' + 10;
            }
            else
            {
                break;
            }

            any = true;
            value = value * radix + d;
            i++;
        }

        return any ? sign * value : double.NaN;
    }

    // ---- Year recap (esync snapshots, ecency/esync-py#108) ----

    // Hive's first year; anything earlier cannot have a recap, so it never costs an upstream call.
    private const int RecapMinYear = 2016;

    private static readonly System.Text.RegularExpressions.Regex RecapCommunity =
        new(@"\Ahive-[0-9]{1,10}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);  // \z: $ also matches before a final newline

    /// <summary>
    /// Upstream path for an account's recap, or null when the value is not a Hive
    /// account name. Route values arrive percent-decoded and the upstream call carries
    /// this service's credentials, so only a real account name may reach the path
    /// (same reasoning as <see cref="PostTipsPath"/>). Lowercased, one leading '@' dropped.
    /// </summary>
    public static string? RecapAccountPath(int year, string? account)
    {
        if (year < RecapMinYear)
        {
            return null;
        }
        var name = (account ?? "").ToLowerInvariant();
        if (name.StartsWith('@'))
        {
            name = name[1..];  // one '@' is a prefix; a second one is no account
        }
        return HiveNames.IsAccountName(name) ? $"recap/{year}/{name}" : null;
    }

    /// <summary>Upstream path for a community's recap, or null unless it is hive-&lt;digits&gt;.</summary>
    public static string? RecapCommunityPath(int year, string? community)
    {
        if (year < RecapMinYear)
        {
            return null;
        }
        var name = (community ?? "").ToLowerInvariant();
        return RecapCommunity.IsMatch(name) ? $"recap/{year}/community/{name}" : null;
    }

    /// <summary>GET /private-api/recap/{year}/{account}: the account's year recap snapshot.</summary>
    public static Task RecapAccount(HttpContext ctx) =>
        RecapPipe(ctx, RecapAccountPath(RecapYear(ctx), FeedsRouteParam(ctx, "account")));

    /// <summary>GET /private-api/recap/{year}/community/{community}: the community's recap.</summary>
    public static Task RecapCommunityGet(HttpContext ctx) =>
        RecapPipe(ctx, RecapCommunityPath(RecapYear(ctx), FeedsRouteParam(ctx, "community")));

    private static int RecapYear(HttpContext ctx) =>
        int.TryParse(ctx.Request.RouteValues["year"]?.ToString(), out var year) ? year : 0;

    private static string? FeedsRouteParam(HttpContext ctx, string name) =>
        ctx.Request.RouteValues[name]?.ToString();

    // ---- Year recap, owner side (#144) ----
    //
    // Rewards, Points and the hide switch are the owner's. The account comes only
    // from the signed code; a body username is never read. The backend's owner
    // routes trust the caller for the account, so every call carries the internal
    // service token (the desk's), and without it configured both routes answer 503
    // before any validation, like the desk routes.

    /// <summary>The upstream call of the owner routes; replaceable so tests can observe it.</summary>
    internal static Func<string, HttpMethod, IEnumerable<KeyValuePair<string, string>>, JsonNode?, Task<UpstreamResponse>>
        RecapUpstream = (endpoint, method, headers, payload) => ApiClient.ApiRequest(endpoint, method, headers, payload);

    /// <summary>Signed-code validation, replaceable for tests (no chain RPC).</summary>
    internal static Func<JsonObject, Task<string?>> RecapValidateCode = ValidateCode;

    /// <summary>
    /// The year a body names: a JSON integer, or null (400). Strings and fractions
    /// are refused rather than coerced, so one year has one spelling.
    /// </summary>
    internal static int? RecapBodyYear(JsonObject body)
    {
        var node = body.Field("year");
        if (!JsVal.IsNumber(node) || JsVal.AsNumber(node) is not double year
            || year != Math.Floor(year) || year < int.MinValue || year > int.MaxValue)
        {
            return null;
        }
        return (int)year;
    }

    /// <summary>
    /// Shared front of both owner routes: token, then the body, signed code and
    /// year. Returns them, or null once it has answered. The body is read only once
    /// the routes are configured, so an unconfigured service answers 503 whatever
    /// was sent, a malformed body included.
    /// </summary>
    private static async Task<(string Token, JsonObject Body, string Account, int Year)?> RecapOwnerFront(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var token = DeskToken;
        if (token == null)
        {
            await ctx.SendText(503, "recap owner routes not configured");
            return null;
        }
        var body = await ctx.ReadBody();
        var account = await RecapValidateCode(body);
        if (string.IsNullOrEmpty(account))
        {
            await ctx.SendText(401, "Unauthorized");
            return null;
        }
        if (RecapBodyYear(body) is not int year)
        {
            await ctx.SendText(400, "Invalid year");
            return null;
        }
        if (year < RecapMinYear)
        {
            await ctx.SendJson(404, new JsonObject { ["reason"] = "not_found" });
            return null;
        }
        return (token, body, account, year);
    }

    /// <summary>POST /private-api/recap/owner {code, year}: the session's own recap, rewards and Points included.</summary>
    public static async Task RecapOwner(HttpContext ctx)
    {
        if (await RecapOwnerFront(ctx) is not var (token, _, account, year))
        {
            return;
        }
        await Upstream.Pipe(RecapUpstream($"recap-owner/{year}/{account}", HttpMethod.Get,
            DeskHeaders(token), null), ctx);
    }

    /// <summary>POST /private-api/recap/visibility {code, year, hidden}: hide or show that year's public recap.</summary>
    public static async Task RecapVisibility(HttpContext ctx)
    {
        // The flag is checked after the front, so an anonymous caller learns nothing
        // about the body grammar before it is refused.
        if (await RecapOwnerFront(ctx) is not var (token, body, account, year))
        {
            return;
        }
        var flag = body.Field("hidden");
        if (JsVal.AsBool(flag) is not bool hidden)  // a JSON true or false only, never coerced
        {
            await ctx.SendText(400, "Invalid hidden");
            return;
        }
        await Upstream.Pipe(RecapUpstream($"recap-owner/{year}/{account}/visibility", HttpMethod.Put,
            DeskHeaders(token), new JsonObject { ["hidden"] = hidden }), ctx);
    }

    private static async Task RecapPipe(HttpContext ctx, string? path)
    {
        if (path == null)
        {
            await ctx.SendJson(404, new JsonObject { ["reason"] = "not_found" });
            return;
        }
        // One snapshot per account or community, the same for every visitor. Kept for
        // minutes only, with no stale window, so a recap its owner hides stops being
        // served soon after.
        ctx.CacheWhenOk(CachePolicy.Recap);
        await Upstream.Pipe(ApiClient.ApiRequest(path, HttpMethod.Get), ctx);
    }
}
