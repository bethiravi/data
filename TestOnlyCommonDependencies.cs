// Only for the standalone test project. Do not copy to the production library.
// These four small dependencies are already supplied by PEC.Common.

using Microsoft.Extensions.Configuration;
using System.Text.Json;
using System.Text.Json.Serialization;

internal static class Share
{
    internal static IConfiguration Configuration { get; set; } = new ConfigurationBuilder().Build();
    internal static bool IsTrue(string value) => value is "Y" or "y" or "true" or "True" or "1";
}

internal static class DateTimeExtensions
{
    public static DateTime AsKind(this DateTime value, DateTimeKind kind = DateTimeKind.Utc) =>
        value.Kind == DateTimeKind.Unspecified || kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, kind)
            : kind == DateTimeKind.Utc ? value.ToUniversalTime() : value.ToLocalTime();
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class HealthCheckEndPointAttribute(int order) : Attribute
{
    public int Order { get; } = order;
}

internal sealed class AutoNumberToStringConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.GetString();
        using var document = JsonDocument.ParseValue(ref reader);
        return document.RootElement.ToString();
    }
    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
