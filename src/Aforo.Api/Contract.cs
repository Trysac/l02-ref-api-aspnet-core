using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aforo.Domain;
using Aforo.Infrastructure;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Aforo.Api;

/// <summary>
/// The Aforo contract 1.0.0 embedded in the assembly (copied from the pinned spec; a test fails if
/// the copies drift): OpenAPI, problem catalog and seed.
/// </summary>
public static class Contract
{
    private static Stream Resource(string name) =>
        Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
        ?? throw new InvalidOperationException($"missing embedded resource {name}");

    public static string ReadText(string name)
    {
        using var r = new StreamReader(Resource(name));
        return r.ReadToEnd();
    }

    private static readonly Lazy<JsonObject> OpenApiDoc = new(() => (JsonObject)YamlToJson(ReadText("openapi.yaml"))!);

    public static JsonObject OpenApi => OpenApiDoc.Value;

    public static JsonObject Problems => (JsonObject)YamlToJson(ReadText("problems.yaml"))!;

    public static SeedFile LoadSeed()
    {
        using var s = Resource("seed-v1.json");
        return SeedFile.Load(s);
    }

    /// <summary>YAML → JSON keeping scalar types: plain scalars become numbers, booleans or null.</summary>
    public static JsonNode? YamlToJson(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return Convert(stream.Documents[0].RootNode);
    }

    private static JsonNode? Convert(YamlNode node) => node switch
    {
        YamlMappingNode m => new JsonObject(m.Children.Select(kv =>
            KeyValuePair.Create(((YamlScalarNode)kv.Key).Value!, Convert(kv.Value)))),
        YamlSequenceNode s => new JsonArray([.. s.Children.Select(Convert)]),
        YamlScalarNode v when v.Style == ScalarStyle.Plain => Plain(v.Value ?? ""),
        YamlScalarNode v => JsonValue.Create(v.Value),
        _ => null,
    };

    private static JsonValue? Plain(string v)
    {
        if (v is "null" or "~" or "")
        {
            return null;
        }
        if (v is "true" or "false")
        {
            return JsonValue.Create(v == "true");
        }
        if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        {
            return JsonValue.Create(l);
        }
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && v.Any(char.IsDigit))
        {
            return JsonValue.Create(d);
        }
        return JsonValue.Create(v);
    }
}

/// <summary>One field error; Key selects the localized message (RN-14).</summary>
public sealed record FieldError(string Field, string Key);

/// <summary>
/// Validates request bodies against <c>#/components/schemas/&lt;Name&gt;</c> of the embedded OpenAPI.
/// It interprets the JSON Schema subset the contract uses (type, required, properties,
/// additionalProperties, lengths, ranges, pattern, enum, const, format, items, minItems,
/// uniqueItems, minProperties, $ref) and maps failures the way the reference oracle does: one
/// JSON Pointer per field and a keyword-based message key. Email is a shape check, so reserved
/// test domains such as aforo.example are valid (issue #8).
/// </summary>
public static partial class Validator
{
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex Email();

    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    public static partial Regex Uuid();

    private const string UriChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~:/?#[]@!$&'()*+,;=%";

    private static JsonObject Schemas => (JsonObject)Contract.OpenApi["components"]!["schemas"]!;

    /// <summary>RFC 3986 absolute URI with an authority; an IRI such as https://Ï is not a URI.</summary>
    public static bool IsUri(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (!UriChars.Contains(s[i], StringComparison.Ordinal))
            {
                return false;
            }
            if (s[i] == '%' && (i + 2 >= s.Length || !Uri.IsHexDigit(s[i + 1]) || !Uri.IsHexDigit(s[i + 2])))
            {
                return false;
            }
        }
        return Uri.TryCreate(s, UriKind.Absolute, out var u) && !string.IsNullOrEmpty(u.Host) && s.Contains("://", StringComparison.Ordinal);
    }

    public static List<FieldError> Errors(string schemaName, JsonNode? instance)
    {
        var errors = new List<FieldError>();
        Check(Schemas[schemaName]!.AsObject(), instance, "", errors);
        return [.. errors.OrderBy(e => e.Field, StringComparer.Ordinal).Distinct()];
    }

    private static string Escape(string token) =>
        token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static JsonObject Resolve(JsonObject schema)
    {
        while (schema["$ref"]?.GetValue<string>() is { } r)
        {
            schema = Schemas[r["#/components/schemas/".Length..]]!.AsObject();
        }
        return schema;
    }

    /// <summary>A schema number, whether YAML loading stored it as long or double.</summary>
    private static double? Num(JsonNode? n) => n switch
    {
        null => null,
        JsonValue v when v.TryGetValue<long>(out var l) => l,
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        _ => null,
    };

    private static string TypeOf(JsonNode? v) => v switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue jv when jv.TryGetValue<bool>(out _) => "boolean",
        JsonValue jv when jv.TryGetValue<string>(out _) => "string",
        JsonValue jv when IsInteger(jv) => "integer",
        _ => "number",
    };

    private static bool IsInteger(JsonValue v) =>
        v.TryGetValue<long>(out _) || (v.TryGetValue<double>(out var d) && Math.Abs(d % 1) < double.Epsilon && !double.IsInfinity(d));

    private static bool TypeMatches(JsonNode? typeNode, string actual)
    {
        var allowed = typeNode is JsonArray a ? a.Select(t => t!.GetValue<string>()) : [typeNode!.GetValue<string>()];
        return allowed.Any(t => t == actual || (t == "number" && actual == "integer"));
    }

    private static void Check(JsonObject schema, JsonNode? v, string path, List<FieldError> errors)
    {
        schema = Resolve(schema);
        if (schema["oneOf"] is JsonArray oneOf)
        {
            var passing = oneOf.Count(s => { var e = new List<FieldError>(); Check(s!.AsObject(), v, path, e); return e.Count == 0; });
            if (passing != 1)
            {
                errors.Add(new(path, "invalid"));
            }
            return;
        }
        if (schema["type"] is { } type && !TypeMatches(type, TypeOf(v)))
        {
            errors.Add(new(path, "type"));
            return;
        }
        if (schema["enum"] is JsonArray en && !en.Any(x => JsonNode.DeepEquals(x, v)))
        {
            errors.Add(new(path, "enum"));
        }
        if (schema["const"] is { } c && !JsonNode.DeepEquals(c, v))
        {
            errors.Add(new(path, "enum"));
        }
        switch (v)
        {
            case JsonObject o:
                CheckObject(schema, o, path, errors);
                break;
            case JsonArray arr:
                if (schema["minItems"]?.GetValue<long>() is { } minItems && arr.Count < minItems)
                {
                    errors.Add(new(path, "length"));
                }
                if (schema["uniqueItems"]?.GetValue<bool>() == true && arr.Select(x => x?.ToJsonString()).Distinct(StringComparer.Ordinal).Count() != arr.Count)
                {
                    errors.Add(new(path, "unique"));
                }
                if (schema["items"] is JsonObject items)
                {
                    for (var i = 0; i < arr.Count; i++)
                    {
                        Check(items, arr[i], $"{path}/{i}", errors);
                    }
                }
                break;
            case JsonValue jv when jv.TryGetValue<string>(out var s):
                CheckString(schema, s, path, errors);
                break;
            case JsonValue jv when jv.TryGetValue<double>(out var n) || jv.TryGetValue<long>(out _):
                n = jv.TryGetValue<double>(out var dd) ? dd : jv.GetValue<long>();
                if ((Num(schema["minimum"]) is { } min && n < min) || (Num(schema["maximum"]) is { } max && n > max))
                {
                    errors.Add(new(path, "range"));
                }
                break;
        }
    }

    private static void CheckObject(JsonObject schema, JsonObject o, string path, List<FieldError> errors)
    {
        var props = schema["properties"] as JsonObject;
        if (schema["required"] is JsonArray req)
        {
            foreach (var r in req.Select(x => x!.GetValue<string>()).Where(r => !o.ContainsKey(r)))
            {
                errors.Add(new($"{path}/{Escape(r)}", "required"));
            }
        }
        if (schema["minProperties"]?.GetValue<long>() is { } minProps && o.Count < minProps)
        {
            errors.Add(new(path, "empty"));
        }
        foreach (var (key, value) in o)
        {
            if (props is not null && props[key] is JsonObject ps)
            {
                Check(ps, value, $"{path}/{Escape(key)}", errors);
            }
            else if (schema["additionalProperties"] is JsonValue ap && ap.GetValue<bool>() == false)
            {
                errors.Add(new($"{path}/{Escape(key)}", "unknown"));
            }
        }
    }

    private static void CheckString(JsonObject schema, string s, string path, List<FieldError> errors)
    {
        var length = new System.Globalization.StringInfo(s).LengthInTextElements;
        if ((schema["minLength"]?.GetValue<long>() is { } minL && length < minL) || (schema["maxLength"]?.GetValue<long>() is { } maxL && length > maxL))
        {
            errors.Add(new(path, "length"));
        }
        if (schema["pattern"]?.GetValue<string>() is { } pattern && !Regex.IsMatch(s, pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100)))
        {
            errors.Add(new(path, "pattern"));
        }
        var ok = schema["format"]?.GetValue<string>() switch
        {
            "email" => Email().IsMatch(s),
            "uuid" => Uuid().IsMatch(s),
            "date-time" => Timestamps.TryParse(s, out _),
            "uri" => IsUri(s),
            _ => true,
        };
        if (!ok)
        {
            errors.Add(new(path, "format"));
        }
    }
}
