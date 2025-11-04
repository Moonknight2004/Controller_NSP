using System.Text.Json.Serialization;

public static class AppConfig
{
    public const int ServerTimeout = 10;
    public const int DiscoveryTimeoutMs = 5000;
}

public class HandshakeRequest
{
    [JsonPropertyName("public_key")]
    public string PublicKey { get; set; } = string.Empty;
    public string device_host { get; set; } = string.Empty;
    public int device_port { get; set; }
}

public class HandshakeResponse
{
    [JsonPropertyName("code")]
    public int Code { get; set; }
    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = string.Empty;
}

public class TagReadPayload
{
    [JsonPropertyName("epc")]
    public string Epc { get; set; } = string.Empty;
    [JsonPropertyName("ReaderId")]
    public string ReaderId { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }
}