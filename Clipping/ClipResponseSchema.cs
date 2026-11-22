using System.Text;
using System.Text.Json;

namespace Clipping;

public sealed class ClipResponseException(string message) : Exception(message);

public static class ClipResponseSchema
{
    public static JsonElement Create(int rangeCount, int count, bool includeQuotes = true)
    {
        object Text(int maximum) => new { type = "string", minLength = 1, maxLength = maximum };
        var properties = new Dictionary<string, object>
        {
            ["rangeId"] = new { type = "integer", minimum = 0, maximum = Math.Max(0, rangeCount - 1) },
            ["title"] = Text(120), ["description"] = Text(500), ["openingHook"] = Text(300),
            ["reason"] = Text(500), ["sourceQuote"] = Text(500),
            ["engagementScore"] = new { type = "integer", minimum = 1, maximum = 10 }
        };
        if (!includeQuotes)
        {
            properties.Remove("openingHook");
            properties.Remove("sourceQuote");
        }
        return JsonSerializer.SerializeToElement(new
        {
            type = "object", additionalProperties = false, required = new[] { "clips" },
            properties = new
            {
                clips = new
                {
                    type = "array", minItems = 0, maxItems = count,
                    items = new { type = "object", additionalProperties = false, required = properties.Keys.ToArray(), properties }
                }
            }
        });
    }

    // Validate exactly the small schema subset emitted above; no external schema/provider dependency.
    public static void Validate(JsonElement value, JsonElement schema, string path = "$")
    {
        var type = schema.GetProperty("type").GetString();
        switch (type)
        {
            case "object":
                if (value.ValueKind != JsonValueKind.Object) throw new ClipResponseException($"{path} must be an object.");
                var properties = schema.GetProperty("properties");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    if (!seen.Add(property.Name)) throw new ClipResponseException($"{path} contains duplicate properties.");
                    if (!properties.TryGetProperty(property.Name, out var definition))
                        throw new ClipResponseException($"{path} contains an unexpected property.");
                    Validate(property.Value, definition, path + "." + property.Name);
                }
                foreach (var required in schema.GetProperty("required").EnumerateArray())
                    if (!seen.Contains(required.GetString()!)) throw new ClipResponseException($"{path} is missing a required property.");
                break;
            case "array":
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < schema.GetProperty("minItems").GetInt32()
                    || value.GetArrayLength() > schema.GetProperty("maxItems").GetInt32())
                    throw new ClipResponseException($"{path} has an invalid array size or type.");
                foreach (var item in value.EnumerateArray()) Validate(item, schema.GetProperty("items"), path + "[]");
                break;
            case "string":
                if (value.ValueKind != JsonValueKind.String) throw new ClipResponseException($"{path} must be a string.");
                var text = value.GetString()!;
                var length = text.EnumerateRunes().Count();
                if (string.IsNullOrWhiteSpace(text) || length < schema.GetProperty("minLength").GetInt32()
                    || length > schema.GetProperty("maxLength").GetInt32() || text.Any(c => char.IsControl(c) && !char.IsWhiteSpace(c)))
                    throw new ClipResponseException($"{path} contains invalid text or exceeds its length limit.");
                break;
            case "integer":
            case "number":
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number)
                    || type == "integer" && number != Math.Truncate(number)
                    || number < schema.GetProperty("minimum").GetDouble() || number > schema.GetProperty("maximum").GetDouble())
                    throw new ClipResponseException($"{path} contains an invalid number.");
                break;
            default: throw new InvalidOperationException("Unsupported internal clip response schema type.");
        }
    }
}