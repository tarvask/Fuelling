using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Logging;

namespace FuelStation.Shared.Infrastructure;

public static class KafkaTopicInitializer
{
    public static async Task EnsureTopicsCreatedAsync(
        string bootstrapServers,
        IEnumerable<TopicSpecification> topics,
        ILogger logger,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        
        var list = topics.ToList();
        using var admin = new AdminClientBuilder(new AdminClientConfig
        {
            BootstrapServers = bootstrapServers
        }).Build();

        try
        {
            await admin.CreateTopicsAsync(list, new CreateTopicsOptions
            {
                RequestTimeout = TimeSpan.FromSeconds(10)
            });
            logger.LogInformation("Created topics: {Topics}", string.Join(", ", list.Select(t => t.Name)));
        }
        catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code == ErrorCode.TopicAlreadyExists))
        {
            logger.LogInformation("Topics already exist: {Topics}", string.Join(", ", list.Select(t => t.Name)));
        }
        // any other exception propagates — that's a real failure
        
        ct.ThrowIfCancellationRequested();
    }
}