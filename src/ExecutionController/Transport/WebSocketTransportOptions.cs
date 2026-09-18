namespace ExecutionController.Transport;

public sealed class WebSocketTransportOptions
{
    public const string SectionName = "WebSocketTransport";

    public string BackendWebSocketUrl { get; set; } = string.Empty;

    /// <summary>Placeholder service-to-service credential (ADR-0002 #1) — pending a human decision
    /// between this shared secret and a Keycloak client-credentials grant. Do not treat as final.</summary>
    public string SharedSecret { get; set; } = string.Empty;

    public int ReconnectDelaySeconds { get; set; } = 5;
}
