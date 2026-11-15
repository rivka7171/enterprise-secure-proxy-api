using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Api.Errors;

namespace EnterpriseProxy.Api.Proxy;

public sealed record ValidatedParameters(
    IReadOnlyDictionary<string, string> Path,
    IReadOnlyList<KeyValuePair<string, string>> Query,
    IReadOnlyList<KeyValuePair<string, JsonElement>> Body);

public static class ParameterValidator
{
    public const string UrlIdName = "urlId";
    private const int DefaultPathQueryMaxLength = 256;
    private const int HardPathQueryMaxLength = 2048;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>urlId is always an opaque identifier, never a URL: a declared rule can only tighten this.</summary>
    private const string OpaqueIdPattern = @"^[A-Za-z0-9_-]{1,64}\z";

    private static ParameterRuleConfig ImplicitUrlIdRule(OperationConfig op) => new(
        UrlIdName,
        op.PathTemplate.Contains("{urlId}", StringComparison.Ordinal) ? ParameterLocation.Path : ParameterLocation.Query,
        Required: true,
        ParameterType.String,
        MaxLength: 64,
        Min: null,
        Max: null,
        Pattern: OpaqueIdPattern);

    public static ValidatedParameters Validate(OperationConfig op, IReadOnlyDictionary<string, JsonElement> json)
    {
        if (!json.TryGetValue(UrlIdName, out var urlId) || urlId.ValueKind == JsonValueKind.Null)
        {
            throw Invalid("missing_urlId", [Problem(UrlIdName, "required")]);
        }

        var rules = op.Rules.Any(r => r.Name == UrlIdName) ? op.Rules : [.. op.Rules, ImplicitUrlIdRule(op)];
        var problems = new List<Dictionary<string, object?>>();
        var path = new Dictionary<string, string>(StringComparer.Ordinal);
        var query = new List<KeyValuePair<string, string>>();
        var body = new List<KeyValuePair<string, JsonElement>>();

        foreach (var rule in rules)
        {
            if (!json.TryGetValue(rule.Name, out var value) || value.ValueKind == JsonValueKind.Undefined)
            {
                if (rule.Required)
                {
                    problems.Add(Problem(rule.Name, "required"));
                }
                continue;
            }

            var violation = Check(rule, value, out var text);
            if (violation is null && rule.Name == UrlIdName && !Matches(text, OpaqueIdPattern))
            {
                violation = "pattern";
            }

            if (violation is not null)
            {
                problems.Add(Problem(rule.Name, violation));
                continue;
            }

            switch (rule.Location)
            {
                case ParameterLocation.Path: path[rule.Name] = text; break;
                case ParameterLocation.Query: query.Add(new(rule.Name, text)); break;
                default: body.Add(new(rule.Name, value)); break;
            }
        }

        var known = rules.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, value) in json.Where(p => !known.Contains(p.Key)))
        {
            if (op.UnknownPolicy == UnknownParameterPolicy.AllowInBody)
            {
                body.Add(new(name, value));
            }
            else
            {
                // The unknown name is not echoed back.
                problems.Add(new Dictionary<string, object?> { ["rule"] = "unknown_parameter" });
            }
        }

        if (problems.Count > 0)
        {
            throw Invalid(string.Join(",", problems.Select(p => p.GetValueOrDefault("rule"))), problems);
        }

        return new ValidatedParameters(path, query, body);
    }

    private static string? Check(ParameterRuleConfig rule, JsonElement value, out string text)
    {
        text = "";
        switch (rule.Type)
        {
            case ParameterType.String:
                if (value.ValueKind != JsonValueKind.String) return "type";
                text = value.GetString()!;
                if (text.Length > MaxLength(rule)) return "max_length";
                break;

            case ParameterType.Integer:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var integer)) return "type";
                if (OutOfRange(rule, integer)) return "range";
                text = integer.ToString(CultureInfo.InvariantCulture);
                break;

            case ParameterType.Decimal:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number)) return "type";
                if (OutOfRange(rule, number)) return "range";
                text = number.ToString(CultureInfo.InvariantCulture);
                break;

            case ParameterType.Boolean:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return "type";
                text = value.GetBoolean() ? "true" : "false";
                break;

            case ParameterType.Guid:
                if (value.ValueKind != JsonValueKind.String || !Guid.TryParseExact(value.GetString(), "D", out var guid)) return "type";
                text = guid.ToString("D");
                break;
        }

        if (rule.Location != ParameterLocation.Body && text.Length > HardPathQueryMaxLength)
        {
            return "max_length";
        }

        return rule.Pattern is not null && !Matches(text, rule.Pattern) ? "pattern" : null;
    }

    private static int MaxLength(ParameterRuleConfig rule) =>
        rule.Location == ParameterLocation.Body
            ? rule.MaxLength ?? int.MaxValue
            : Math.Min(rule.MaxLength ?? DefaultPathQueryMaxLength, HardPathQueryMaxLength);

    private static bool OutOfRange(ParameterRuleConfig rule, decimal value) =>
        (rule.Min is not null && value < rule.Min) || (rule.Max is not null && value > rule.Max);

    private static bool Matches(string text, string pattern)
    {
        try
        {
            return Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, RegexTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return false; // fail closed
        }
        catch (ArgumentException)
        {
            return false; // broken pattern in configuration
        }
    }

    private static Dictionary<string, object?> Problem(string parameter, string rule) =>
        new() { ["parameter"] = parameter, ["rule"] = rule };

    private static ProxyException Invalid(string reason, List<Dictionary<string, object?>> problems) =>
        new(ProxyError.InvalidParameters, reason, new Dictionary<string, object?> { ["errors"] = problems });
}
