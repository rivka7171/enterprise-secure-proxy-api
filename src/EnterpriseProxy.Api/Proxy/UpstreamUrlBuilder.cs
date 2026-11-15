using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Errors;
using EnterpriseProxy.Api.Security;

namespace EnterpriseProxy.Api.Proxy;

public static partial class UpstreamUrlBuilder
{
    [GeneratedRegex(@"^[A-Za-z0-9._~-]+\z")]
    private static partial Regex SafeSegment();

    public static Uri Build(OperationConfig operation, DestinationConfig destination, ValidatedParameters parameters)
    {
        var baseUri = new Uri(destination.BaseUrl);
        EnsureAddressAllowed(baseUri, destination);

        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        var path = new StringBuilder(basePath);

        if (operation.PathTemplate == "/")
        {
            path.Append('/');
        }
        else
        {
            foreach (var segment in operation.PathTemplate[1..].Split('/'))
            {
                path.Append('/').Append(ResolveSegment(segment, parameters));
            }
        }

        var query = string.Join("&", parameters.Query.Select(p =>
            $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        var expectedPath = path.ToString();
        var candidate = new Uri(
            $"{baseUri.Scheme}://{baseUri.Authority}{expectedPath}{(query.Length > 0 ? "?" + query : "")}",
            UriKind.Absolute);

        var unchanged = candidate.Scheme == baseUri.Scheme
                        && string.Equals(candidate.IdnHost, baseUri.IdnHost, StringComparison.OrdinalIgnoreCase)
                        && candidate.Port == baseUri.Port
                        && candidate.AbsolutePath == expectedPath // no dot-segment or encoding rewrite
                        && (basePath.Length == 0 || expectedPath == basePath || expectedPath.StartsWith(basePath + "/", StringComparison.Ordinal));
        if (!unchanged)
        {
            throw new ProxyException(ProxyError.InvalidConfiguration, "url_escaped_configured_base");
        }

        return candidate;
    }

    private static string ResolveSegment(string segment, ValidatedParameters parameters)
    {
        if (segment.Length > 2 && segment[0] == '{' && segment[^1] == '}')
        {
            var name = segment[1..^1];
            var value = parameters.Path.GetValueOrDefault(name) ?? "";
            if (!SafeSegment().IsMatch(value) || value is "." or "..")
            {
                throw new ProxyException(
                    ProxyError.InvalidParameters,
                    "unsafe_path_value",
                    new Dictionary<string, object?>
                    {
                        ["errors"] = new[] { new Dictionary<string, object?> { ["parameter"] = name, ["rule"] = "path_safety" } },
                    });
            }
            return value;
        }

        return segment; // literal, already validated as configuration
    }

    private static void EnsureAddressAllowed(Uri baseUri, DestinationConfig destination)
    {
        var host = baseUri.IdnHost;
        var blocked = AddressGuard.IsLocalName(host)
                      || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && AddressGuard.IsBlocked(ip, destination.AllowPrivateAddress));
        if (blocked)
        {
            throw new ProxyException(ProxyError.InvalidConfiguration, "blocked_address");
        }
    }
}

public static class RequestBodyBuilder
{
    public static byte[]? Build(string method, ValidatedParameters parameters)
    {
        if (!ConfigValidator.BodyMethods.Contains(method))
        {
            return null;
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in parameters.Body)
            {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }
}
