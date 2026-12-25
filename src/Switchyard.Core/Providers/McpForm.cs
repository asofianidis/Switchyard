using System.Globalization;
using System.Text.Json.Nodes;

namespace Switchyard.Core.Providers;

/// <summary>Turns the form that an MCP server or an agent asks for, a flat JSON schema, into questions and the answers back into values.</summary>
static class McpForm
{
    /// <summary>What to ask the user on behalf of a server: to fill in a form or to open a page. Null when that cannot be shown.</summary>
    public static InputRequest? Request(string key, string server, string? message, JsonNode? schema, string? url)
    {
        if (url is not null)
            return Uri.TryCreate(url, UriKind.Absolute, out var page) && page.Scheme is "https" or "http"
                ? new InputRequest(key, $"{server}: {message ?? "asks you to open a page"}", url, null, [new("accept", "Open the page", ChoiceKind.Allow), new("decline", "Decline", ChoiceKind.Deny)], []) { Url = url } : null;
        if (schema.Obj("properties") is { Count: 0 }) // Nothing to fill in, so it is a yes or a no.
            return new InputRequest(key, $"{server}: {message ?? "asks for your approval"}", null, null, [new("accept", "Allow", ChoiceKind.Allow), new("decline", "Deny", ChoiceKind.Deny)], []);
        return Questions(schema) is { } questions ? new InputRequest(key, $"{server}: {message ?? "needs some details"}", null, null, [], questions) : null;
    }

    public static Notice Declined(string server, string? message, string? url) => new($"{server} asked for something Switchyard cannot show, so it was declined. {message} {url}".TrimEnd());

    /// <summary>The answer in the protocol's own words. A page has no content, and an empty form an empty one.</summary>
    public static JsonObject Reply(JsonNode? schema, InputAnswer answer) => answer switch
    {
        { Answers: { } filled } => new JsonObject { ["action"] = "accept", ["content"] = Content(schema, filled) },
        { ChoiceId: "accept" } => new JsonObject { ["action"] = "accept", ["content"] = schema is null ? null : new JsonObject() },
        _ => new JsonObject { ["action"] = "decline", ["content"] = null },
    };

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
