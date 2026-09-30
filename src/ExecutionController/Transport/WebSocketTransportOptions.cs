namespace ExecutionController.Transport;

public sealed class WebSocketTransportOptions
{
    public const string SectionName = "WebSocketTransport";

    public string BackendWebSocketUrl { get; set; } = string.Empty;

    /// <summary>Placeholder service-to-service credential (ADR-0002 #1).</summary>
    public string SharedSecret { get; set; } = string.Empty;

    public int ReconnectDelaySeconds { get; set; } = 5;
}
