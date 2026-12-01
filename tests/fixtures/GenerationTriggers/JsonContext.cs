using System.Text.Json.Serialization;

namespace TriggerApp;

public sealed class Poco
{
    public int Id { get; set; }

    public string? Label { get; set; }
}

[JsonSerializable(typeof(Poco))]
public partial class AppJsonContext : JsonSerializerContext
{
}

public sealed class Alpha
{
    public int Value { get; set; }
}

public sealed class Beta
{
    public string? Value { get; set; }
}

[JsonSerializable(typeof(Alpha))]
[JsonSerializable(typeof(Beta), TypeInfoPropertyName = "BetaInfo")]
public partial class MultipleJsonContext : JsonSerializerContext
{
}
