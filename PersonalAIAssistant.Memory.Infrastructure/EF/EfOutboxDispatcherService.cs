using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PersonalAIAssistant.Memory.Events;
using PersonalAIAssistant.Memory.Infrastructure.Messaging;
using PersonalAIAssistant.Memory.Infrastructure.Security;

namespace PersonalAIAssistant.Memory.Infrastructure.EF
{
    public class EfOutboxDispatcherService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<EfOutboxDispatcherService> _logger;
        private readonly int _batchSize = 20;
        private readonly TimeSpan _delay = TimeSpan.FromSeconds(2);

        public EfOutboxDispatcherService(IServiceScopeFactory scopeFactory, ILogger<EfOutboxDispatcherService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetService<EventStoreDbContext>();
                    if (db == null)
                    {
                        await Task.Delay(_delay, stoppingToken);
                        continue;
                    }

                    var dispatched = await DispatchPendingBatchAsync(scope.ServiceProvider, db, stoppingToken);
                    if (dispatched == 0)
                    {
                        await Task.Delay(_delay, stoppingToken);
                        continue;
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "EF Outbox dispatcher encountered an error");
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }

        // Outbox contract: MemoryEvent messages are published to their partitioned broker queue;
        // AccessAssignmentCreatedEvent is owned by AccessAssignmentConsumer and provisions the grant.
        // Keep these dispatch paths explicit so a producer cannot silently be treated as a MemoryEvent.
        // This is public so integration tests can exercise the database-to-consumer boundary.
        public async Task<int> DispatchPendingBatchAsync(CancellationToken cancellationToken = default)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<EventStoreDbContext>();
            return await DispatchPendingBatchAsync(scope.ServiceProvider, db, cancellationToken);
        }

        private async Task<int> DispatchPendingBatchAsync(
            IServiceProvider services,
            EventStoreDbContext db,
            CancellationToken cancellationToken)
        {
            var docs = await db.OutboxMessages
                .TagWith("UserAction: EfOutboxDispatcher.GetPendingMessages | User: system | Tenant: system")
                .Where(o => o.DispatchedAt == null)
                .OrderBy(o => o.OccurredAt)
                .Take(_batchSize)
                .ToListAsync(cancellationToken);

            foreach (var doc in docs)
            {
                try
                {
                    if (string.Equals(doc.MessageType, "AccessAssignmentCreatedEvent", StringComparison.Ordinal))
                    {
                        var consumer = services.GetRequiredService<AccessAssignmentConsumer>();
                        await consumer.ProcessAssignmentAsync(doc.Payload, cancellationToken);
                    }
                    else
                    {
                        var eventType = typeof(MemoryEvent).Assembly.GetTypes().FirstOrDefault(t => t.Name == doc.MessageType);
                        if (eventType == null)
                        {
                            throw new InvalidOperationException($"Unknown outbox message type '{doc.MessageType}' for message {doc.MessageId}.");
                        }

                        var evt = (MemoryEvent?)System.Text.Json.JsonSerializer.Deserialize(doc.Payload, eventType);
                        if (evt == null)
                        {
                            throw new InvalidOperationException($"Failed to deserialize outbox payload for message {doc.MessageId}.");
                        }

                        if (string.IsNullOrEmpty(evt.Traceparent))
                        {
                            evt.Traceparent = PersonalAIAssistant.Memory.Core.Observability.W3CTraceContext.Create().ToString();
                        }

                        var sendEndpointProvider = services.GetRequiredService<ISendEndpointProvider>();
                        var endpoint = await sendEndpointProvider.GetSendEndpoint(
                            new Uri($"queue:{MemoryEventPartitioning.GetQueueName(evt.AggregateId)}"));
                        await endpoint.Send((object)evt, sendContext =>
                        {
                            sendContext.Headers.Set(PersonalAIAssistant.Memory.Core.Observability.W3CTraceContext.HeaderName, evt.Traceparent);
                        }, cancellationToken);
                    }

                    doc.DispatchedAt = DateTime.UtcNow;
                    doc.Attempts += 1;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to publish EF outbox message {MessageId}", doc.MessageId);
                    doc.Attempts += 1;
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            return docs.Count;
        }
    }
}
