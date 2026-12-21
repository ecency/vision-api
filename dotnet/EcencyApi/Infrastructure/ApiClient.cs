using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EcencyApi.Infrastructure;

/// <summary>
/// Port of src/server/helper.ts apiRequest / promoted-entries helpers.
/// PRIVATE_API_AUTH is a base64-encoded JSON object of extra headers; when it
/// can't be decoded the request fails like the Node version does.
/// </summary>
public static class ApiClient
{
    public sealed class ApiAuthException : Exception
    {
        public ApiAuthException() : base("Api auth couldn't be create!") { }
    }

    /// <summary>
    /// The header that identifies this service to the backends behind the private API.
    /// PRIVATE_API_AUTH must carry it: ePoints refuses reader-bound calls (Listen status
    /// and unlock) without it, comparing it to its own VAPI_UPSTREAM_AUTH, so both sides
    /// hold the same value.
    /// </summary>
    public const string IdentityHeader = "X-Vapi-Auth";

    /// <summary>Where the auth bundle and the private API address come from; tests swap them.</summary>
    internal static Func<string> AuthSource = () => Config.PrivateApiAuth;
    internal static Func<string> AddrSource = () => Config.PrivateApiAddr;

    /// <summary>
    /// True when PRIVATE_API_AUTH decodes and carries a non-empty identity header.
    /// Checked at startup, so a deployment that would be refused upstream says so loudly.
    /// </summary>
    public static bool HasIdentity()
    {
        var auth = MakeApiAuth();
        return auth != null && auth.Any(kv =>
            kv.Key.Equals(IdentityHeader, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value));
    }

    private static Dictionary<string, string>? MakeApiAuth()
    {
        var encoded = AuthSource().Trim();
        if (encoded.Length == 0)
        {
            return null;
        }

        try
        {
            var buffer = B64u.DecodeLenient(encoded);
            if (buffer == null || buffer.Length == 0)
            {
                return null;
            }

            var parsed = JsonNode.Parse(Encoding.UTF8.GetString(buffer));
            if (parsed is not JsonObject obj)
            {
                return null;
            }

            var headers = new Dictionary<string, string>();
            foreach (var kv in obj)
            {
                headers[kv.Key] = kv.Value switch
                {
                    JsonValue v when JsVal.TryGetStringLenient(v, out var s) => s,
                    null => "null",
                    _ => kv.Value.ToJsonString(),
                };
            }
            return headers;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The overload an interpolated endpoint binds to, so its values are checked by
    /// <see cref="UpstreamPath"/>. One that fails answers 400 and is not sent.
    /// </summary>
    public static Task<UpstreamResponse> ApiRequest(
        UpstreamPath endpoint,
        HttpMethod method,
        IEnumerable<KeyValuePair<string, string>>? extraHeaders = null,
        JsonNode? payload = null,
        IEnumerable<KeyValuePair<string, string?>>? query = null,
        int timeoutMs = Upstream.DefaultTimeoutMs) =>
        endpoint.Value is { } path
            ? ApiRequest(path, method, extraHeaders, payload, query, timeoutMs)
            : Task.FromResult(BadRequest());

    private static UpstreamResponse BadRequest() => new()
    {
        Status = 400,
        RawText = "Bad Request",
        Bytes = Encoding.UTF8.GetBytes("Bad Request"),
        Headers = new HttpResponseHeaders2(new HttpResponseMessage()),
    };

    /// <summary>No endpoint has "." or ".." segments; one that does was built from a bad value.</summary>
    private static bool HasDotSegment(string endpoint)
    {
        var path = endpoint.Split(['?', '#'], 2)[0];
        path = Uri.UnescapeDataString(Uri.UnescapeDataString(path));
        return path.Split('/', '\\').Any(segment => segment.Trim() is "." or "..");
    }

    /// <summary>
    /// apiRequest(endpoint, method, extraHeaders, payload, params, timeout).
    /// Throws ApiAuthException when PRIVATE_API_AUTH is unusable (Node rejects
    /// the promise, which pipe() turns into a 500).
    /// </summary>
    public static Task<UpstreamResponse> ApiRequest(
        string endpoint,
        HttpMethod method,
        IEnumerable<KeyValuePair<string, string>>? extraHeaders = null,
        JsonNode? payload = null,
        IEnumerable<KeyValuePair<string, string?>>? query = null,
        int timeoutMs = Upstream.DefaultTimeoutMs)
    {
        if (HasDotSegment(endpoint))
        {
            return Task.FromResult(BadRequest());
        }

        var headers = RequiredAuthHeaders();
        if (extraHeaders != null)
        {
            headers.AddRange(extraHeaders);
        }

        return Upstream.BaseApiRequest(
            $"{AddrSource()}/{endpoint}", method, headers, payload, query, timeoutMs);
    }

    /// <summary>
    /// PRIVATE_API_AUTH headers every upstream call carries. Throws the same way the
    /// Node version failed when they can't be built, so a misconfigured deployment is
    /// loud rather than silently unauthenticated.
    /// </summary>
    private static List<KeyValuePair<string, string>> RequiredAuthHeaders()
    {
        var apiAuth = MakeApiAuth();
        if (apiAuth == null)
        {
            Console.Error.WriteLine("Api auth couldn't be create!");
            throw new ApiAuthException();
        }

        var headers = new List<KeyValuePair<string, string>>();
        foreach (var kv in apiAuth)
        {
            headers.Add(kv);
        }
        return headers;
    }

    /// <summary>
    /// multipart/form-data variant of ApiRequest, for endpoints carrying a file.
    /// Applies the same PRIVATE_API_AUTH headers and fails the same way when they
    /// can't be built.
    /// </summary>
    public static Task<UpstreamResponse> ApiMultipartRequest(
        string endpoint,
        MultipartFormDataContent content,
        int timeoutMs = Upstream.DefaultTimeoutMs)
    {
        return Upstream.BaseMultipartRequest(
            $"{AddrSource()}/{endpoint}", content, RequiredAuthHeaders(), timeoutMs);
    }

    /// <summary>fetchPromotedEntries + getPromotedEntries (5-minute cached, shuffled).</summary>
    public static async Task<JsonArray> GetPromotedEntries(int limit, int shortContent)
    {
        var cacheKey = $"promotedentries-{shortContent}-{limit}";
        var promoted = MemCache.Get<JsonArray>(cacheKey);

        if (promoted == null)
        {
            try
            {
                promoted = await FetchPromotedEntries(limit, shortContent);
                if (promoted.Count > 0)
                {
                    MemCache.Set(cacheKey, promoted, 300);
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"warn: failed to fetch promoted {e.Message}");
                promoted = new JsonArray();
            }
        }

        Shuffle(promoted);
        return promoted;
    }

    private static async Task<JsonArray> FetchPromotedEntries(int limit, int shortContent)
    {
        var resp = await ApiRequest(
            $"promoted-posts?limit={limit}&short_content={shortContent}", HttpMethod.Get);

        if (resp.Json is not JsonArray list)
        {
            return new JsonArray();
        }

        // random pick 18 (matches list.sort(() => Math.random() - 0.5).filter(i < 18))
        Shuffle(list);

        var result = new JsonArray();
        var taken = 0;
        foreach (var item in list.ToArray())
        {
            if (taken >= 18) break;
            if (item is JsonObject o && o.TryGetPropertyValue("post_data", out var postData) && postData != null)
            {
                o.Remove("post_data");
                result.Add(postData);
                taken++;
            }
            else
            {
                // items without post_data are filtered out but still consumed a slot
                // in the Node version's filter(x, i => i < 18) BEFORE the map — mirror that:
                taken++;
            }
        }

        return result;
    }

    private static void Shuffle(JsonArray arr)
    {
        // Fisher-Yates; Node uses sort(() => Math.random() - 0.5), which is a
        // (biased) shuffle — randomness is the observable behavior, not the bias.
        var items = arr.ToArray();
        foreach (var item in items)
        {
            arr.Remove(item);
        }
        var rng = Random.Shared;
        for (var i = items.Length - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
        foreach (var item in items)
        {
            arr.Add(item);
        }
    }
}
