// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Windfang.Core;

/// <summary>JSON-Einstellungen für API, Datenbankspalten und Verlauf.</summary>
public static class WindfangJson
{
    private const string InnerPath = "windfang.path";

    /// <summary>
    /// Für die API: camelCase, Aufzählungen als Text, Zeiten in UTC mit Millisekunden, unbekannte Felder sind ein Fehler.
    /// </summary>
    public static JsonSerializerOptions Api { get; } = Freeze(Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
    }));

    /// <summary>Für Spalten: wie die API, aber unbekannte Felder werden übergangen (Daten einer neueren Fassung).</summary>
    public static JsonSerializerOptions Column { get; } = Freeze(Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    /// <summary>Text einer JSON-Spalte.</summary>
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Column);

    /// <summary>Wert einer JSON-Spalte.</summary>
    public static T? Read<T>(string? text) => string.IsNullOrEmpty(text) ? default : JsonSerializer.Deserialize<T>(text, Column);

    /// <summary>Liste aus einer JSON-Spalte, nie <c>null</c>.</summary>
    public static IReadOnlyList<string> ReadList(string? text) => Read<string[]>(text) ?? [];

    /// <summary>JSON-Objekt aus einer Spalte, nie <c>null</c>.</summary>
    public static JsonObject ReadObject(string? text) =>
        string.IsNullOrEmpty(text) ? [] : JsonNode.Parse(text) as JsonObject ?? [];

    /// <summary>Übernimmt die gemeinsamen Regeln in vorhandene Einstellungen (auch die von ASP.NET).</summary>
    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.PropertyNameCaseInsensitive = false;
        options.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping; // Antworten sind nie HTML (nosniff, application/json)
        options.MaxDepth = 64;
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        options.Converters.Add(new UtcTimeConverter());
        options.Converters.Add(new OptionalConverterFactory());
        return options;
    }

    /// <summary>Stelle eines Lesefehlers in der Schreibweise der API, z. B. <c>members[0].kind</c>; leer, wenn unbekannt.</summary>
    public static string PathOf(JsonException exception)
    {
        var outer = exception.Path?.TrimStart('$').TrimStart('.') ?? "";
        var inner = exception.Data[InnerPath] as string ?? "";
        return outer.Length == 0 || inner.Length == 0 ? outer + inner : inner[0] == '[' ? outer + inner : $"{outer}.{inner}";
    }

    private static JsonSerializerOptions Freeze(JsonSerializerOptions options)
    {
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    /// <summary>Zeiten einheitlich als <c>2026-12-23T09:15:00.000Z</c>.</summary>
    private sealed class UtcTimeConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            return Times.TryParse(text, out var time) ? time : throw new JsonException("Zeit nicht lesbar (ISO 8601 mit Zeitzone erwartet).");
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) => writer.WriteStringValue(Times.Format(value));
    }

    private sealed class OptionalConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Optional<>);

        public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(OptionalConverter<>).MakeGenericType(type.GetGenericArguments()))!;
    }

    private sealed class OptionalConverter<T> : JsonConverter<Optional<T>>
    {
        public override bool HandleNull => true;

        public override Optional<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null && default(T) is not null) throw new JsonException("Wert darf nicht null sein.");
            try
            {
                return new Optional<T>(JsonSerializer.Deserialize<T>(ref reader, options)!, true);
            }
            catch (JsonException ex)
            {
                // Der äußere Aufruf ergänzt den Pfad nur an Ausnahmen ohne eigenen; der innere wird deshalb getrennt mitgegeben.
                var located = new JsonException(ex.Message, ex);
                located.Data[InnerPath] = PathOf(ex);
                throw located;
            }
        }

        public override void Write(Utf8JsonWriter writer, Optional<T> value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value.Value, options);
    }
}

/// <summary>Zeitangaben an den Rändern: ISO 8601 in UTC.</summary>
public static class Times
{
    /// <summary>Text mit Millisekunden, z. B. <c>2026-12-23T09:15:00.000Z</c>.</summary>
    public static string Format(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Liest ISO 8601; ohne Zeitzone gilt UTC, ein reines Datum ist 0 Uhr UTC.</summary>
    public static bool TryParse(string? text, out DateTimeOffset time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text) || text.Length < 10 || !char.IsAsciiDigit(text[0]) || text[4] != '-') return false;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);
    }
}
