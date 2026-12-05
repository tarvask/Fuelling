using FuelStation.PaymentService.Infrastructure;
using Microsoft.Extensions.Hosting;
using Confluent.Kafka;
using FuelStation.Shared.Constants;

namespace FuelStation.PaymentService.Services;

public class KafkaConsumerService : BackgroundService
{
    private readonly string _bootstrapServers;
    private readonly PaymentMessageProcessor _processor;

    public KafkaConsumerService(KafkaConfigurationProvider kafkaConfigProvider,
        PaymentMessageProcessor processor)
    {
        _bootstrapServers = kafkaConfigProvider.BootstrapServers;
        _processor = processor;
        Console.WriteLine($"[KafkaConsumerService] Kafka bootstrap servers: {_bootstrapServers}");
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consumerConfig = new ConsumerConfig
        {
            BootstrapServers = _bootstrapServers,
            GroupId = KafkaGroups.PaymentService,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        };

        var consumer = new ConsumerBuilder<string, string>(consumerConfig).Build();
        consumer.Subscribe(new[]
        {
            KafkaTopics.FuellingCompleted,
        });

        return Task.Run(async () =>
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ConsumeAsync(consumer, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    // normal termination
                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"PaymentService error: {ex.Message}");
                    // to avoid spamming on serious errors
                    await Task.Delay(1000, stoppingToken);
                }
            }
            consumer.Close();
        }, stoppingToken);
    }

    private async Task ConsumeAsync(IConsumer<string, string> consumer, CancellationToken stoppingToken)
    {
        var cr = consumer.Consume(stoppingToken);
        await _processor.ProcessAsync(cr, consumer, stoppingToken);
    }
}