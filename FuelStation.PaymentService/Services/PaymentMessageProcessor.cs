using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using FuelStation.PaymentService.Infrastructure;
using FuelStation.PaymentService.Models;
using FuelStation.Shared.Constants;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;

namespace FuelStation.PaymentService.Services;

public class PaymentMessageProcessor
{
    private static readonly ActivitySource ActivitySource = new(OpenTelemetryConstants.PaymentServiceSource);
    private static readonly TextMapPropagator Propagator = Propagators.DefaultTextMapPropagator;
    
    private readonly IPaymentProcessingService _paymentService;
    private readonly DlqProducerService _dlqProducer;
    
    private readonly int _maxRetries;
    private readonly Func<TimeSpan, CancellationToken, Task>? _delay;

    public PaymentMessageProcessor(IPaymentProcessingService paymentService, DlqProducerService dlqProducer,
        int maxRetries = 3,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _paymentService = paymentService;
        _dlqProducer = dlqProducer;
        _maxRetries = maxRetries;
        _delay = delay;
    }
    
    public async Task ProcessAsync(ConsumeResult<string,string> cr, IConsumer<string, string> consumer, CancellationToken stoppingToken)
    {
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
        
        if (_paymentService.Validate(fuelEvent) == false)
        {
            await SendToDlqAndCommitAsync(cr, consumer,
                new InvalidOperationException($"Unknown fuel type: {fuelEvent.FuelType}"),
                retryCount: 0, activity, "unknown_fuel_type", stoppingToken);
            return;
        }

        Exception? lastException = await RetryHelper.ExecuteWithRetryAsync(_ =>
        {
            _paymentService.ProcessPayment(fuelEvent);
            consumer.Commit(cr);
            return Task.CompletedTask;
        }, _maxRetries, stoppingToken, delay: _delay);

        // all retries exhausted → DLQ
        if (lastException != null)
        {
            await SendToDlqAndCommitAsync(cr, consumer, lastException, _maxRetries, activity, "processing_failed",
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
            cr,
            exception,
            retryCount,
            stoppingToken);

        consumer.Commit(cr);
    }
}