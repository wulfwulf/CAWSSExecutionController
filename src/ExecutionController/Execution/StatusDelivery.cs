using Contracts;

namespace ExecutionController.Execution;

/// <summary>Signals that a StatusChangedEvent reached the Backend API, which the transport reports right
/// after sending it.</summary>
public sealed class StatusDelivery
{
    public event EventHandler<StatusChangedEvent>? Delivered;

    public void Report(StatusChangedEvent statusChangedEvent) => Delivered?.Invoke(this, statusChangedEvent);
}
