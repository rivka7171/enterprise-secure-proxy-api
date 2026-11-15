using System.Text.RegularExpressions;
using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Data.Entities;

namespace EnterpriseProxy.Api.Proxy;

public static partial class ConfigValidator
{
    public static readonly IReadOnlySet<string> AllowedMethods =
        new HashSet<string>(StringComparer.Ordinal) { "GET", "POST", "PUT", "PATCH", "DELETE" };

    public static readonly IReadOnlySet<string> BodyMethods =
        new HashSet<string>(StringComparer.Ordinal) { "POST", "PUT", "PATCH" };

    [GeneratedRegex(@"^[A-Za-z0-9._~-]+\z")]
    private static partial Regex LiteralSegment();

    [GeneratedRegex(@"^\{([A-Za-z][A-Za-z0-9_]{0,63})\}\z")]
    private static partial Regex Placeholder();

    public static string? Check(OperationConfig op)
    {
        if (!AllowedMethods.Contains(op.Method))
        {
            return "method_not_allowed_in_config";
        }

        if (op.MaxRequestBytes < 1 || op.TimeoutSeconds is < 1)
        {
            return "limit_not_positive";
        }

        var placeholders = PlaceholdersOf(op.PathTemplate);
        if (placeholders is null)
        {
            return "path_template";
        }

        var pathRules = op.Rules.Where(r => r.Location == ParameterLocation.Path).Select(r => r.Name).ToList();
        if (placeholders.Count != placeholders.Distinct().Count()
            || !placeholders.OrderBy(n => n, StringComparer.Ordinal).SequenceEqual(pathRules.OrderBy(n => n, StringComparer.Ordinal)))
        {
            return "path_placeholders_do_not_match_rules";
        }

        if (op.RequiresEncryption
            && (op.Encryption is not { Enabled: true } || op.Encryption.Algorithm != "AES-256-GCM"))
        {
            return "encryption_profile";
        }

        return null;
    }

    private static List<string>? PlaceholdersOf(string template)
    {
        if (!template.StartsWith('/'))
        {
            return null;
        }

        var names = new List<string>();
        if (template == "/")
        {
            return names;
        }

        foreach (var segment in template[1..].Split('/'))
        {
            var placeholder = Placeholder().Match(segment);
            if (placeholder.Success)
            {
                names.Add(placeholder.Groups[1].Value);
            }
            else if (!LiteralSegment().IsMatch(segment) || segment is "." or "..")
            {
                return null;
            }
        }
        return names;
    }

    public static string? Check(DestinationConfig d)
    {
        if (!Uri.TryCreate(d.BaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return "base_url";
        }

        if (d.AllowedPorts.Count == 0 ? uri.Port != 443 : !d.AllowedPorts.Contains(uri.Port))
        {
            return "port_not_allowed";
        }

        if (string.IsNullOrWhiteSpace(d.Name) || d.TimeoutSeconds < 1 || d.MaxConcurrency < 1 || d.MaxResponseBytes < 1)
        {
            return "limit_not_positive";
        }

        return null;
    }
}
