using EnterpriseProxy.Api.Errors;

namespace EnterpriseProxy.Api.Proxy;

public static class HeaderFilter
{
    public const int MaxValueLength = 1024;

    private static readonly HashSet<string> HardDeny = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Proxy-Authorization", "Cookie", "Host", "Connection", "Proxy-Connection", "Keep-Alive",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Content-Length", "Content-Type", "Content-Encoding",
        "Accept-Encoding", "Expect", "Forwarded", "X-Correlation-Id",
        // Many upstream frameworks honour these, which would let the caller choose the method or path.
        "X-HTTP-Method-Override", "X-HTTP-Method", "X-Method-Override", "X-Original-URL", "X-Rewrite-URL",
    };

    private static readonly HashSet<string> ResponseAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Language", "ETag", "Last-Modified", "Retry-After",
    };

    public static bool IsHardDenied(string name) =>
        HardDeny.Contains(name) || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase);

    public static bool IsAllowedResponseHeader(string name) => ResponseAllowlist.Contains(name);

    public static IReadOnlyList<KeyValuePair<string, string>> SelectRequestHeaders(
        IHeaderDictionary incoming, IReadOnlySet<string> allowed)
    {
        var selected = new List<KeyValuePair<string, string>>();
        foreach (var name in allowed.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (IsHardDenied(name) || !incoming.TryGetValue(name, out var values) || values.Count == 0)
            {
                continue;
            }

            var value = string.Join(", ", values.ToArray());
            if (value.Length > MaxValueLength || value.Any(c => c is < ' ' and not '\t' || c > '~'))
            {
                throw new ProxyException(
                    ProxyError.InvalidParameters,
                    "invalid_header_value",
                    new Dictionary<string, object?>
                    {
                        ["errors"] = new[] { new Dictionary<string, object?> { ["header"] = name, ["rule"] = "invalid_value" } },
                    });
            }

            selected.Add(new(name, value));
        }
        return selected;
    }
}
