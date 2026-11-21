using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aforo.Api;

#pragma warning disable CA1032, CA1064 // a control-flow exception of this service, not a public API

/// <summary>An error rendered as application/problem+json (RFC 9457).</summary>
public sealed class ProblemException(string code, IReadOnlyList<FieldError>? errors = null,
    IReadOnlyDictionary<string, string>? headers = null, string? detail = null) : Exception(code)
{
    public string Code { get; } = code;
    public IReadOnlyList<FieldError> Errors { get; } = errors ?? [];
    public IReadOnlyDictionary<string, string> Headers { get; } = headers ?? new Dictionary<string, string>();
    public string? Detail { get; } = detail;

    public static ProblemException NotFound() => new("not-found");
    public static ProblemException Forbidden() => new("forbidden");
    public static ProblemException Invalid(string field, string key) => new("validation-failed", [new(field, key)]);
    public static ProblemException Malformed(string param, string key) => new("malformed-request", [new(param, key)]);
}

/// <summary>The problem catalog (contract/problems.yaml) and RN-14 language negotiation.</summary>
public sealed class ProblemCatalog
{
    private static readonly string[] UsedCodes =
    [
        "malformed-request", "idempotency-key-required", "invalid-cursor", "unauthorized", "invalid-credentials",
        "refresh-reused", "forbidden", "not-found", "method-not-allowed", "email-taken", "slug-taken",
        "member-exists", "last-owner", "booking-exists", "event-full", "event-not-bookable", "invalid-transition",
        "capacity-below-taken", "event-not-editable", "cancellation-window-closed", "check-in-window-closed",
        "idempotency-in-progress", "precondition-failed", "precondition-required", "payload-too-large",
        "validation-failed", "idempotency-mismatch", "rate-limited", "internal-error",
    ];

    private static readonly Dictionary<string, (string En, string Es)> FieldMessages = new(StringComparer.Ordinal)
    {
        ["required"] = ("This field is required", "Este campo es obligatorio"),
        ["unknown"] = ("Unknown property", "Propiedad desconocida"),
        ["type"] = ("Wrong type", "Tipo incorrecto"),
        ["format"] = ("Invalid format", "Formato no válido"),
        ["range"] = ("Value out of range", "Valor fuera de rango"),
        ["length"] = ("Invalid length", "Longitud no válida"),
        ["empty"] = ("At least one property is required", "Se requiere al menos una propiedad"),
        ["pattern"] = ("Does not match the expected pattern", "No coincide con el patrón esperado"),
        ["enum"] = ("Value not allowed", "Valor no permitido"),
        ["unique"] = ("Items must be unique", "Los elementos deben ser únicos"),
        ["invalid"] = ("Invalid value", "Valor no válido"),
        ["start_future"] = ("start must be in the future", "start debe estar en el futuro"),
        ["start_before_end"] = ("start must be before end", "start debe ser anterior a end"),
        ["venue_unknown"] = ("Unknown venue", "Sede desconocida"),
        ["timezone"] = ("Unknown time zone", "Zona horaria desconocida"),
        ["user_unknown"] = ("No user with this email", "No existe un usuario con este correo"),
        ["url_private"] = ("URL resolves to a private or loopback address", "La URL apunta a una dirección privada o local"),
    };

    private readonly string typeBase;
    private readonly Dictionary<string, (int Status, string En, string Es)> entries = new(StringComparer.Ordinal);

    public ProblemCatalog(JsonObject catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        typeBase = catalog["typeBase"]!.GetValue<string>();
        foreach (var p in catalog["problems"]!.AsArray())
        {
            var title = p!["title"]!;
            entries[p["code"]!.GetValue<string>()] = ((int)p["status"]!.GetValue<long>(), title["en"]!.GetValue<string>(), title["es"]!.GetValue<string>());
        }
        // Every code this service raises must exist: fail at start, not at runtime.
        var missing = UsedCodes.Where(c => !entries.ContainsKey(c)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("problems.yaml lacks: " + string.Join(", ", missing));
        }
    }

    public int Status(string code) => entries[code].Status;

    public static string FieldMessage(string key, string lang)
    {
        var m = FieldMessages.TryGetValue(key, out var v) ? v : FieldMessages["invalid"];
        return lang == "es" ? m.Es : m.En;
    }

    /// <summary>The problem body (field order of the oracle and the other twins).</summary>
    public byte[] Render(ProblemException p, string lang, string path, string traceId)
    {
        ArgumentNullException.ThrowIfNull(p);
        var e = entries[p.Code];
        var body = new JsonObject
        {
            ["type"] = typeBase + p.Code,
            ["title"] = lang == "es" ? e.Es : e.En,
            ["status"] = e.Status,
        };
        if (!string.IsNullOrEmpty(p.Detail))
        {
            body["detail"] = p.Detail;
        }
        if (!string.IsNullOrEmpty(path))
        {
            body["instance"] = path;
        }
        body["code"] = p.Code;
        if (p.Errors.Count > 0)
        {
            body["errors"] = new JsonArray([.. p.Errors.Select(f => (JsonNode)new JsonObject
            {
                ["field"] = f.Field,
                ["message"] = FieldMessage(f.Key, lang),
            })]);
        }
        body["traceId"] = traceId;
        return JsonSerializer.SerializeToUtf8Bytes(body, Json.Options);
    }

    /// <summary>
    /// es or en from Accept-Language: highest q first, ties keep header order, q=0 skipped,
    /// the primary subtag decides; default en (the reference oracle's rule).
    /// </summary>
    public static string Negotiate(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return "en";
        }
        var ranked = header.Split(',').Select((part, index) =>
        {
            var pieces = part.Trim().Split(';');
            var tag = pieces[0].Trim().ToLowerInvariant();
            var q = 1.0;
            foreach (var param in pieces.Skip(1))
            {
                var kv = param.Trim().Split('=', 2);
                if (kv[0].Trim() == "q")
                {
                    q = kv.Length == 2 && double.TryParse(kv[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
                }
            }
            return (q, index, tag);
        }).Where(t => t.tag.Length > 0 && t.q > 0).OrderByDescending(t => t.q).ThenBy(t => t.index);
        foreach (var (_, _, tag) in ranked)
        {
            var primary = tag.Split('-')[0];
            if (primary is "es" or "en")
            {
                return primary;
            }
        }
        return "en";
    }
}

/// <summary>Shared JSON options: no HTML escaping (bodies are JSON, not HTML).</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
