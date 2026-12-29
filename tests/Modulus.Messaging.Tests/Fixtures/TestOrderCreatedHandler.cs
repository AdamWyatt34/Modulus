using Modulus.Messaging.Abstractions;

namespace Modulus.Messaging.Tests.Fixtures;

public class TestOrderCreatedHandler : IIntegrationEventHandler<TestOrderCreatedEvent>
{
    private readonly Lock _sync = new();

    public List<TestOrderCreatedEvent> HandledEvents { get; } = [];

    public Task Handle(TestOrderCreatedEvent @event, CancellationToken cancellationToken = default)
    {
        // Transports may deliver concurrently; serialize mutation of the capture list.
        lock (_sync)
        {
            HandledEvents.Add(@event);
        }

        return Task.CompletedTask;
    }
}
