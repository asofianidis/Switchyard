using System.Globalization;
using System.Text.Json.Nodes;

namespace Switchyard.Core.Providers;

/// <summary>Turns the form an MCP server asks for, a flat JSON schema, into questions and the answers back into values.</summary>
static class McpForm
{
    /// <summary>Null when the form has a kind of field that cannot be shown.</summary>
    public static IReadOnlyList<Question>? Questions(JsonNode? schema)
    {
        if (schema.Obj("properties") is not { Count: > 0 } fields) return null;
        var required = (schema?["required"] as JsonArray)?.Select(r => r!.GetValue<string>()).ToHashSet() ?? [];
        var questions = new List<Question>();
        foreach (var (name, field) in fields)
        {
            var type = field.Str("type");
            var options = Options(field);
            if (type is not ("string" or "number" or "integer" or "boolean" or "array") || (type == "array" && options.Count == 0)) return null;
            var title = field.Str("title") ?? name;
            questions.Add(new Question(name, title, field.Str("description") is { } about ? $"{title}: {about}" : title,
                options.Select(o => new QuestionOption(o.Label, null)).ToList(), type == "array")
            {
                Optional = !required.Contains(name),
                OptionsOnly = options.Count > 0,
                Number = type switch { "integer" => NumberKind.Whole, "number" => NumberKind.Any, _ => NumberKind.None },
            });
        }
        return questions;
    }

    public static JsonObject Content(JsonNode? schema, IReadOnlyDictionary<string, string> answers)
    {
        var content = new JsonObject();
        foreach (var (name, field) in schema.Obj("properties") ?? [])
        {
            if (!answers.TryGetValue(name, out var answer) || answer.Length == 0) continue;
            var options = Options(field);
            JsonNode Value(string label) => options.FirstOrDefault(o => o.Label == label).Value?.DeepClone() ?? JsonValue.Create(label);
            content[name] = field.Str("type") switch
            {
                "integer" => long.Parse(answer, CultureInfo.CurrentCulture),
                "number" => double.Parse(answer, CultureInfo.CurrentCulture),
                "array" => new JsonArray([.. answer.Split(Question.Separator).Select(Value)]),
                _ => Value(answer),
            };
        }
        return content;
    }

    static List<(string Label, JsonNode Value)> Options(JsonNode? field)
    {
        if (field.Str("type") == "boolean") return [("Yes", JsonValue.Create(true)), ("No", JsonValue.Create(false))];
        var source = field.Str("type") == "array" ? field.Obj("items") : field;
        if ((source?["oneOf"] ?? source?["anyOf"]) is JsonArray titled)
            return titled.Where(o => o?["const"] is not null).Select(o => (o.Str("title") ?? o!["const"]!.ToString(), o!["const"]!)).ToList();
        if (source?["enum"] is not JsonArray values) return [];
        var names = field?["enumNames"] as JsonArray;
        return values.Select((v, i) => (names is not null && i < names.Count ? names[i]!.ToString() : v!.ToString(), v!)).ToList();
    }
}
