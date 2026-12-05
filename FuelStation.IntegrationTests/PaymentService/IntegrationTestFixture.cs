using FuelStation.IntegrationTests.Shared;
using FuelStation.PaymentService.Services;
using FuelStation.Shared.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.Kafka;

namespace FuelStation.IntegrationTests.PaymentService;

public class IntegrationTestFixture : IAsyncLifetime
{
    private KafkaContainer _kafkaContainer = null!;

    public string KafkaBootstrapServers { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        _kafkaContainer = new KafkaBuilder()
            .WithImage(ContainerImages.Kafka)
            .Build();

        await _kafkaContainer.StartAsync();
        KafkaBootstrapServers = _kafkaContainer.GetBootstrapAddress();

        // explicit topic creation — mirror prod behavior, do not rely on auto-create
        await KafkaTopicInitializer.EnsureTopicsCreatedAsync(
            KafkaBootstrapServers,
            PaymentServiceTopics.Specs(),
            NullLogger.Instance);
    }

    public async Task DisposeAsync()
    {
        await _kafkaContainer.DisposeAsync();
    }
}