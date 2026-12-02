using System.Text.Json;
using System.Text.Json.Serialization;
using NoorCut.Core.Model;
using NoorCut.Core.Time;

namespace NoorCut.Core.Serialization;

/// <summary>Single source of truth for how the domain model becomes JSON (.noorcut files AND undo snapshots).</summary>
public static class ProjectJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions(indented: true);
    public static readonly JsonSerializerOptions CompactOptions = CreateOptions(indented: false);

    private static JsonSerializerOptions CreateOptions(bool indented)
    {
        var o = new JsonSerializerOptions
        {
            WriteIndented = indented,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        o.Converters.Add(new RationalJsonConverter());
        return o;
    }

    public static string Serialize(Project p, bool indented = true) =>
        JsonSerializer.Serialize(p, indented ? Options : CompactOptions);

    public static byte[] SerializeUtf8(Project p, bool indented = false) =>
        JsonSerializer.SerializeToUtf8Bytes(p, indented ? Options : CompactOptions);

    public static Project Deserialize(string json) =>
        JsonSerializer.Deserialize<Project>(json, Options) ?? throw new InvalidDataException("Project file is empty.");

    public static Project Deserialize(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize<Project>(utf8, Options) ?? throw new InvalidDataException("Project data is empty.");

    public static T DeepClone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value, CompactOptions), CompactOptions)!;
}

/// <summary>Rationals are stored as "30000/1001" strings so they are human-readable and exact.</summary>
public sealed class RationalJsonConverter : JsonConverter<Rational>
{
    public override Rational Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number) return FrameRates.FromApproximate(reader.GetDouble());
        var s = reader.GetString();
        return Rational.TryParse(s, out var r) ? r : throw new JsonException($"Invalid rational '{s}'.");
    }

    public override void Write(Utf8JsonWriter writer, Rational value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
