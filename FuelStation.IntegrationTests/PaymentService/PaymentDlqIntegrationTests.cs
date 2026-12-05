using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using FuelStation.PaymentService.Services;
using FuelStation.Shared.Constants;
using System.Globalization;

namespace FuelStation.IntegrationTests.PaymentService;

public class PaymentDlqIntegrationTests : IClassFixture<IntegrationTestFixture>
{
    private readonly string _bootstrapServers;

    public PaymentDlqIntegrationTests(IntegrationTestFixture fixture)
    {
        _bootstrapServers = fixture.KafkaBootstrapServers;
    }

    [Fact]
    public async Task SendToDlqAsync_RealKafka_RoundtripsMessageWithAllHeaders()
    {
        //# Arrange
        var uniqueKey = $"session-{Guid.NewGuid():N}";
        var cr = new ConsumeResult<string, string>
        {
            Topic = KafkaTopics.FuellingCompleted,
            Partition = new Partition(2),
            Offset = new Offset(12345),
            Message = new Message<string, string>
            {
                Key = uniqueKey,
                Value = "original-payload",
                Headers = new Headers()
            }
        };
        var exception = new InvalidOperationException("boom");

        using var dlqProducer = new DlqProducerService(
            new ProducerBuilder<string, string>(new ProducerConfig
            {
                BootstrapServers = _bootstrapServers
            }).Build());

        //# Act
        await dlqProducer.SendToDlqAsync(
            KafkaTopics.FuelingCompletedDlq, cr, exception, retryCount: 3, CancellationToken.None);

        //# Assert
        var received = ConsumeByKey(
            KafkaTopics.FuelingCompletedDlq, uniqueKey, TimeSpan.FromSeconds(30));

        Assert.NotNull(received);
        Assert.Equal("original-payload", received.Message.Value);
        Assert.Equal(uniqueKey, received.Message.Key);

        var h = received.Message.Headers;
        Assert.Equal("InvalidOperationException", GetHeader(h, "x-error-type"));
        Assert.Equal("boom", GetHeader(h, "x-error-message"));
        Assert.Equal("3", GetHeader(h, "x-retry-count"));
        Assert.Equal(KafkaTopics.FuellingCompleted, GetHeader(h, "x-original-topic"));
        Assert.Equal("2", GetHeader(h, "x-original-partition"));
        Assert.Equal("12345", GetHeader(h, "x-original-offset"));
        Assert.NotNull(GetHeader(h, "x-failed-at"));
    }
    
    [Fact]
    public async Task DlqTopic_HasExpectedRetentionPolicy()
    {
        //# Arrange
        using var admin = new AdminClientBuilder(new AdminClientConfig
        {
            BootstrapServers = _bootstrapServers
        }).Build();

        //# Act
        var configs = await admin.DescribeConfigsAsync(new[]
        {
            new ConfigResource
            {
                Type = ResourceType.Topic,
                Name = KafkaTopics.FuelingCompletedDlq
            }
        });

        //# Assert
        var topicConfig = configs.Single();
        var retention = topicConfig.Entries.Single(e => e.Key == "retention.ms").Value;
        var expectedMs = (long)TimeSpan.FromDays(30).TotalMilliseconds;

        Assert.Equal(expectedMs.ToString(CultureInfo.InvariantCulture), retention.Value);
    }

    private ConsumeResult<string, string>? ConsumeByKey(string topic, string key, TimeSpan timeout)
    {
        var cfg = new ConsumerConfig
        {
            BootstrapServers = _bootstrapServers,
            GroupId = $"dlq-test-{Guid.NewGuid():N}",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        };
        using var consumer = new ConsumerBuilder<string, string>(cfg).Build();
        consumer.Subscribe(new[] { topic });

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                var r = consumer.Consume(TimeSpan.FromMilliseconds(200));
                if (r is null) continue;
                if (r.Message.Key == key) return r;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            consumer.Close();
        }

        return null;
    }

    private static string? GetHeader(Headers? headers, string key)
    {
        if (headers == null) return null;
        return headers.TryGetLastBytes(key, out var bytes) ? Encoding.UTF8.GetString(bytes) : null;
    }
}