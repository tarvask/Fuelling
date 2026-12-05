using System.Globalization;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using FuelStation.PaymentService.Models;
using FuelStation.PaymentService.Services;
using FuelStation.Shared.Constants;
using NSubstitute;

namespace FuelStation.Tests;

public class PaymentMessageProcessorTests
{
    private readonly IPaymentProcessingService _paymentService = Substitute.For<IPaymentProcessingService>();
    private readonly IProducer<string, string> _producer = Substitute.For<IProducer<string, string>>();
    private readonly IConsumer<string, string> _consumer = Substitute.For<IConsumer<string, string>>();
    private readonly PaymentMessageProcessor _sut;
    private readonly CancellationToken _ct = CancellationToken.None;

    public PaymentMessageProcessorTests()
    {
        var dlqProducer = new DlqProducerService(_producer);
        _sut = new PaymentMessageProcessor(
            _paymentService,
            dlqProducer,
            maxRetries: 3,
            delay: (_, _) => Task.CompletedTask);
    }
    
    [Fact]
    public async Task ProcessAsync_HappyPath_ProcessesPayment_Commits_DoesNotSendToDlq()
    {
        //# Arrange
        var evt = new FuelingCompletedEvent
        {
            StationId = "st1",
            SessionId = "s1",
            FuelType = "Ai95",
            Litres = 50
        };
        var cr = CreateConsumeResult(JsonSerializer.Serialize(evt));
        var captured = CaptureDlqMessages();

        _paymentService.Validate(Arg.Any<FuelingCompletedEvent>()).Returns(true);

        //# Act
        await _sut.ProcessAsync(cr, _consumer, _ct);

        //# Assert
        // payment processed exactly once, no retries
        _paymentService.Received(1).Validate(Arg.Any<FuelingCompletedEvent>());
        _paymentService.Received(1).ProcessPayment(Arg.Any<FuelingCompletedEvent>());

        // offset committed
        _consumer.Received(1).Commit(cr);

        // DLQ untouched
        Assert.Empty(captured);
        await _producer.DidNotReceive().ProduceAsync(
            Arg.Any<string>(),
            Arg.Any<Message<string, string>>(),
            Arg.Any<CancellationToken>());
    }
    
    [Fact]
    public async Task ProcessAsync_AllRetriesExhausted_SendsToDlqWithFinalException_AndCommits()
    {
        //# Arrange
        var evt = new FuelingCompletedEvent
        {
            StationId = "st1",
            SessionId = "s1",
            FuelType = "Ai95",
            Litres = 50
        };
        var cr = CreateConsumeResult(JsonSerializer.Serialize(evt));
        var captured = CaptureDlqMessages();

        _paymentService.Validate(Arg.Any<FuelingCompletedEvent>()).Returns(true);

        var lastError = new InvalidOperationException("payment gateway timeout");
        _paymentService
            .When(x => x.ProcessPayment(Arg.Any<FuelingCompletedEvent>()))
            .Do(_ => throw lastError);

        //# Act
        await _sut.ProcessAsync(cr, _consumer, _ct);

        //# Assert
        // exactly maxRetries attempts (no more, no less)
        _paymentService.Received(3).ProcessPayment(Arg.Any<FuelingCompletedEvent>());

        // DLQ received the message exactly once
        var msg = Assert.Single(captured);

        // retryCount = 3 (not 2, not 4) — the value passed to SendToDlq
        Assert.Equal("3", GetHeader(msg.Headers, "x-retry-count"));

        // the LAST exception's details are what reached the DLQ
        Assert.Equal("InvalidOperationException", GetHeader(msg.Headers, "x-error-type"));
        Assert.Equal("payment gateway timeout", GetHeader(msg.Headers, "x-error-message"));

        // original payload and origin preserved
        Assert.Equal(KafkaTopics.FuellingCompleted, GetHeader(msg.Headers, "x-original-topic"));
        Assert.Equal("0", GetHeader(msg.Headers, "x-original-partition"));
        Assert.Equal("42", GetHeader(msg.Headers, "x-original-offset"));

        // committed (message left the main topic; DLQ is the recovery path)
        _consumer.Received(1).Commit(cr);
    }
    
    [Fact]
    public async Task ProcessAsync_InvalidJson_SendsToDlqWithRetryCountZero_Commits_SkipsProcessing()
    {
        //# Arrange
        var cr = CreateConsumeResult("not a json at all");
        var captured = CaptureDlqMessages();

        //# Act
        await _sut.ProcessAsync(cr, _consumer, _ct);

        //# Assert
        // payment not touched
        _paymentService.DidNotReceive().Validate(Arg.Any<FuelingCompletedEvent>());
        _paymentService.DidNotReceive().ProcessPayment(Arg.Any<FuelingCompletedEvent>());

        // DLQ produced exactly once to the right topic
        await _producer.Received(1).ProduceAsync(
            KafkaTopics.FuelingCompletedDlq,
            Arg.Any<Message<string, string>>(),
            _ct);

        // offset committed (message is not lost)
        _consumer.Received(1).Commit(cr);

        // DLQ headers carry the failure context
        var msg = Assert.Single(captured);
        Assert.Equal("0", GetHeader(msg.Headers, "x-retry-count"));
        Assert.Equal("JsonException", GetHeader(msg.Headers, "x-error-type"));
        Assert.False(string.IsNullOrEmpty(GetHeader(msg.Headers, "x-error-message")));

        // original payload preserved verbatim
        Assert.Equal("not a json at all", msg.Value);
        Assert.Equal("session-1", msg.Key);
    }
    
    [Fact]
    public async Task ProcessAsync_MissingStationId_SendsToDlqWithJsonException_SkipsProcessing()
    {
        //# Arrange
        var evt = new FuelingCompletedEvent
        {
            StationId = "",
            SessionId = "s1",
            FuelType = "Ai95",
            Litres = 50
        };
        var cr = CreateConsumeResult(JsonSerializer.Serialize(evt));
        var captured = CaptureDlqMessages();

        //# Act
        await _sut.ProcessAsync(cr, _consumer, _ct);

        //# Assert
        // no payment processing
        _paymentService.DidNotReceive().Validate(Arg.Any<FuelingCompletedEvent>());
        _paymentService.DidNotReceive().ProcessPayment(Arg.Any<FuelingCompletedEvent>());

        // DLQ got the message with retryCount=0 and JsonException type
        var msg = Assert.Single(captured);
        Assert.Equal("0", GetHeader(msg.Headers, "x-retry-count"));
        Assert.Equal("JsonException", GetHeader(msg.Headers, "x-error-type"));
        Assert.Contains("missing required fields",
            GetHeader(msg.Headers, "x-error-message"));

        // committed
        _consumer.Received(1).Commit(cr);
    }
    
    [Fact]
    public async Task ProcessAsync_ValidateFails_SendsToDlqWithUnknownFuelType_SkipsProcessing()
    {
        //# Arrange
        var evt = new FuelingCompletedEvent
        {
            StationId = "st1",
            SessionId = "s1",
            FuelType = "UnknownFuel",
            Litres = 50
        };
        var cr = CreateConsumeResult(JsonSerializer.Serialize(evt));
        var captured = CaptureDlqMessages();

        _paymentService.Validate(Arg.Any<FuelingCompletedEvent>()).Returns(false);

        //# Act
        await _sut.ProcessAsync(cr, _consumer, _ct);

        //# Assert
        // Validate called once, ProcessPayment never
        _paymentService.Received(1).Validate(Arg.Any<FuelingCompletedEvent>());
        _paymentService.DidNotReceive().ProcessPayment(Arg.Any<FuelingCompletedEvent>());

        // DLQ with retryCount=0 and InvalidOperationException
        var msg = Assert.Single(captured);
        Assert.Equal("0", GetHeader(msg.Headers, "x-retry-count"));
        Assert.Equal("InvalidOperationException", GetHeader(msg.Headers, "x-error-type"));
        Assert.Contains("UnknownFuel", GetHeader(msg.Headers, "x-error-message"));

        // committed, no retries
        _consumer.Received(1).Commit(cr);
    }
    
    [Fact]
    public async Task ProcessAsync_PaymentFailsEveryRetry_AndDlqProducerFails_ThrowsWithoutCommitting()
    {
        //# Arrange
        var evt = new FuelingCompletedEvent
        {
            StationId = "st1",
            SessionId = "s1",
            FuelType = "Ai95",
            Litres = 50
        };
        var cr = CreateConsumeResult(JsonSerializer.Serialize(evt));

        _paymentService.Validate(Arg.Any<FuelingCompletedEvent>()).Returns(true);
        _paymentService
            .When(x => x.ProcessPayment(Arg.Any<FuelingCompletedEvent>()))
            .Do(_ => throw new InvalidOperationException("payment failed"));

        // DLQ producer fails
        _producer
            .ProduceAsync(
                Arg.Any<string>(),
                Arg.Any<Message<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException<DeliveryResult<string, string>>(
                new KafkaException(ErrorCode.Local_Fail)));

        //# Act
        await Assert.ThrowsAnyAsync<KafkaException>(() =>
            _sut.ProcessAsync(cr, _consumer, _ct));

        //# Assert
        // 3 attempts made, no more (maxRetries = 3, delay mocked to no-op)
        _paymentService.Received(3).ProcessPayment(Arg.Any<FuelingCompletedEvent>());

        // DLQ producer attempted exactly once (the final send)
        await _producer.Received(1).ProduceAsync(
            KafkaTopics.FuelingCompletedDlq,
            Arg.Any<Message<string, string>>(),
            Arg.Any<CancellationToken>());

        // offset NOT committed → message will be redelivered by broker
        _consumer.DidNotReceive().Commit(Arg.Any<ConsumeResult<string, string>>());
    }
    
    [Fact]
    public async Task ProcessAsync_CancellationDuringRetry_DoesNotSendToDlq_DoesNotCommit()
    {
        //# Arrange
        using var cts = new CancellationTokenSource();
        var evt = new FuelingCompletedEvent { StationId = "st1", SessionId = "s1", FuelType = "Ai95", Litres = 50 };
        var cr = CreateConsumeResult(JsonSerializer.Serialize(evt));
        var captured = CaptureDlqMessages();

        _paymentService.Validate(Arg.Any<FuelingCompletedEvent>()).Returns(true);
        _paymentService
            .When(x => x.ProcessPayment(Arg.Any<FuelingCompletedEvent>()))
            .Do(_ =>
            {
                cts.Cancel();                          // simulate shutdown mid-flight
                throw new OperationCanceledException(cts.Token);
            });

        //# Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _sut.ProcessAsync(cr, _consumer, cts.Token));

        //# OCE propagated — not swallowed, not converted to DLQ message
        Assert.Empty(captured);
        _consumer.DidNotReceive().Commit(Arg.Any<ConsumeResult<string, string>>());
    }
    
    [Fact]
    public async Task ProcessAsync_SendsToDlq_PreservesOriginalTopicPartitionOffset()
    {
        //# Arrange
        var cr = CreateConsumeResult(
            "not a json",
            key: "session-1");
        cr.Topic = KafkaTopics.FuellingCompleted;
        cr.Partition = new Partition(3);
        cr.Offset = new Offset(12345);

        var captured = CaptureDlqMessages();

        //# Act
        await _sut.ProcessAsync(cr, _consumer, _ct);

        //# Assert
        // origin headers
        var msg = Assert.Single(captured);
        Assert.Equal(KafkaTopics.FuellingCompleted, GetHeader(msg.Headers, "x-original-topic"));
        Assert.Equal("3", GetHeader(msg.Headers, "x-original-partition"));
        Assert.Equal("12345", GetHeader(msg.Headers, "x-original-offset"));

        // failed_at is a parseable ISO-8601 UTC timestamp
        var failedAt = GetHeader(msg.Headers, "x-failed-at");
        Assert.NotNull(failedAt);
        Assert.True(DateTime.TryParse(failedAt, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var parsed));
        Assert.Equal(DateTimeKind.Utc, parsed.Kind);
        Assert.True(parsed <= DateTime.UtcNow.AddSeconds(1));

        // existing headers still there (regression)
        Assert.Equal("0", GetHeader(msg.Headers, "x-retry-count"));
        Assert.Equal("JsonException", GetHeader(msg.Headers, "x-error-type"));
    }
    
    private List<Message<string, string>> CaptureDlqMessages()
    {
        var captured = new List<Message<string, string>>();
        _producer
            .ProduceAsync(
                Arg.Any<string>(),
                Arg.Do<Message<string, string>>(captured.Add),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new DeliveryResult<string, string>()));
        return captured;
    }

    private static ConsumeResult<string, string> CreateConsumeResult(
        string value,
        string key = "session-1",
        Headers? headers = null)
    {
        return new ConsumeResult<string, string>
        {
            Topic = KafkaTopics.FuellingCompleted,
            Partition = new Partition(0),
            Offset = new Offset(42),
            Message = new Message<string, string>
            {
                Key = key,
                Value = value,
                Headers = headers ?? new Headers()
            }
        };
    }

    private static string? GetHeader(Headers? headers, string key)
    {
        if (headers == null) return null;
        return headers.TryGetLastBytes(key, out var bytes) ? Encoding.UTF8.GetString(bytes) : null;
    }
}