using FuelStation.PaymentService.Infrastructure;
using Microsoft.Extensions.Hosting;
using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using System.Text.Json;
using FuelStation.PaymentService.Models;
using FuelStation.Shared.Constants;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;

namespace FuelStation.PaymentService.Services;

public class KafkaConsumerService : BackgroundService
{
    private static readonly ActivitySource ActivitySource = new(OpenTelemetryConstants.PaymentServiceSource);
    private static readonly TextMapPropagator Propagator = Propagators.DefaultTextMapPropagator;
    private readonly string _bootstrapServers;
    private readonly PaymentProcessingService _paymentService;
    private readonly DlqProducerService _dlqProducer;

    public KafkaConsumerService(KafkaConfigurationProvider kafkaConfigProvider,
        PaymentProcessingService paymentService,
        DlqProducerService dlqProducer)
    {
        _bootstrapServers = kafkaConfigProvider.BootstrapServers;
        _paymentService = paymentService;
        _dlqProducer = dlqProducer;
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

        var parentContext = Propagator.Extract(
            default,
            cr.Message.Headers,
            (headers, key) =>
            {
                var bytes = headers.TryGetLastBytes(key, out var value) ? value : null;
                return bytes != null ? new[] { Encoding.UTF8.GetString(bytes) } : Enumerable.Empty<string>();
            });

        Baggage.Current = parentContext.Baggage;
        
        using var activity = ActivitySource.StartActivity(
            OpenTelemetryConstants.PaymentServiceActivity,
            ActivityKind.Consumer,
            parentContext.ActivityContext);
        
        if (activity != null)
        {
            // add baggage items as span tags for easier filtering in Jaeger
            foreach (var item in Baggage.Current)
            {
                activity.SetTag($"{OpenTelemetryConstants.BaggageKeys.BaggagePrefix}{item.Key}", item.Value);
            }
        }
        
        // deserialize — straight to DLQ on failure
        FuelingCompletedEvent? fuelEvent;
        try
        {
            fuelEvent = JsonSerializer.Deserialize<FuelingCompletedEvent>(cr.Message.Value);
            if (fuelEvent == null
                || string.IsNullOrEmpty(fuelEvent.StationId)
                || string.IsNullOrEmpty(fuelEvent.SessionId))
            {
                throw new JsonException("Message payload missing required fields");
            }
        }
        catch (Exception ex)
        {
            await SendToDlqAndCommitAsync(cr, consumer, ex, retryCount: 0, activity, "deserialization_failed", stoppingToken);
            return;
        }

        if (activity != null)
        {
            // business tags only after successful deserialize
            activity.SetTag(OpenTelemetryConstants.SpanKeys.SessionId, fuelEvent.SessionId);
            activity.SetTag(OpenTelemetryConstants.SpanKeys.StationId, fuelEvent.StationId);
            activity.SetTag(OpenTelemetryConstants.SpanKeys.FuelType, fuelEvent.FuelType);
            activity.SetTag(OpenTelemetryConstants.SpanKeys.FuelLitres, fuelEvent.Litres);
        }
        
        const int maxRetries = 3;
        Exception? lastException = await RetryHelper.ExecuteWithRetryAsync(_ =>
        {
            _paymentService.ProcessPayment(fuelEvent);
            consumer.Commit(cr);
            return Task.CompletedTask;
        }, maxRetries, stoppingToken);

        // all retries exhausted → DLQ
        if (lastException != null)
        {
            await SendToDlqAndCommitAsync(cr, consumer, lastException, maxRetries, activity, "processing_failed",
                stoppingToken);
        }
    }
    
    private async Task SendToDlqAndCommitAsync(
        ConsumeResult<string, string> cr,
        IConsumer<string, string> consumer,
        Exception exception,
        int retryCount,
        Activity? activity,
        string reason,
        CancellationToken stoppingToken)
    {
        activity?.SetTag("dlq.sent", true);
        activity?.SetTag("dlq.reason", reason);
        activity?.SetTag("dlq.retry_count", retryCount);
        activity?.SetStatus(ActivityStatusCode.Error, exception.Message);

        Console.WriteLine($"[DLQ] reason={reason}, retries={retryCount}, error={exception.Message}");

        await _dlqProducer.SendToDlqAsync(
            KafkaTopics.FuelingCompletedDlq,
            cr.Message.Key,
            cr.Message.Value,
            cr.Message.Headers,
            exception,
            retryCount,
            stoppingToken);

        consumer.Commit(cr);
    }
}