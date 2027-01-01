using System.Text.Json;

namespace GPOE26.ActivityEvents;

/// <summary>
/// Enveloppe standard d'un événement métier GPOE26 (ADR-0002).
/// </summary>
public sealed record ActivityEventEnvelope(
    Guid EventId,
    string EventType,
    int SchemaVersion,
    DateTimeOffset OccurredAt,
    string Producer,
    string AggregateType,
    string AggregateId,
    Guid? UserId,
    Guid? WorkspaceId,
    Guid? AgentRunId,
    string? TraceId,
    string PayloadJson);

/// <summary>
/// Garde-fou de confidentialité (ADR-0012) : interdit l'écriture de secrets, jetons,
/// mots de passe ou contenus de prompts/réponses dans les payloads d'événements Outbox.
/// </summary>
public static class ActivityPayloadGuard
{
    public const int MaxPayloadBytes = 16 * 1024;

    private static readonly HashSet<string> ForbiddenPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "password",
        "passwordhash",
        "password_hash",
        "apikey",
        "api_key",
        "secret",
        "clientsecret",
        "client_secret",
        "accesstoken",
        "access_token",
        "refreshtoken",
        "refresh_token",
        "idtoken",
        "id_token",
        "authorization",
        "prompt",
        "prompttext",
        "prompt_text",
        "systemprompt",
        "system_prompt",
        "responsetext",
        "response_text",
        "completion",
        "completiontext",
        "completion_text",
        "rawbody",
        "raw_body"
    };

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public static string SerializeAndValidate(object? payload)
    {
        var json = payload is null
            ? "{}"
            : payload is string rawJson
                ? rawJson
                : JsonSerializer.Serialize(payload, SerializerOptions);

        ValidateJson(json);
        return json;
    }

    public static void ValidateJson(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
            throw new ArgumentException("Le payload JSON d'un événement ne peut pas être vide.", nameof(payloadJson));

        if (System.Text.Encoding.UTF8.GetByteCount(payloadJson) > MaxPayloadBytes)
        {
            throw new ArgumentException(
                $"Le payload d'un événement dépasse la limite autorisée de {MaxPayloadBytes} octets.",
                nameof(payloadJson));
        }

        using var doc = JsonDocument.Parse(payloadJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Le payload d'un événement doit être un objet JSON.", nameof(payloadJson));
        }

        ScanElement(doc.RootElement);
    }

    private static void ScanElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (ForbiddenPropertyNames.Contains(prop.Name))
                    {
                        throw new InvalidOperationException(
                            $"Le champ sensible '{prop.Name}' est interdit dans un payload d'événement Activity (ADR-0012).");
                    }

                    ScanElement(prop.Value);
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    ScanElement(item);
                }
                break;
        }
    }
}
