using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCodeGoAdapter.Configuration;

// Invalid is a read-only sentinel. It preserves isolation when one endpoint has an unusable route.
public enum RouteMode { Direct, AdapterHost, Invalid }

internal sealed class RouteModeConverter : JsonConverter<RouteMode>
{
    public override RouteMode Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString() switch
            {
                "Direct" => RouteMode.Direct,
                "AdapterHost" => RouteMode.AdapterHost,
                _ => RouteMode.Invalid
            };
        reader.Skip();
        return RouteMode.Invalid;
    }

    public override void Write(Utf8JsonWriter writer, RouteMode value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch
        {
            RouteMode.Direct => "Direct",
            RouteMode.AdapterHost => "AdapterHost",
            _ => throw new JsonException("Invalid route mode.")
        });
}
