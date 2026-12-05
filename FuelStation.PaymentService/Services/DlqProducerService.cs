using System.Diagnostics;
using System.Globalization;
using System.Text;
using Confluent.Kafka;
using FuelStation.Shared.Constants;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;

namespace FuelStation.PaymentService.Services;

public class DlqProducerService : IDisposable
{
    private static readonly ActivitySource ActivitySource = new(OpenTelemetryConstants.PaymentServiceSource);
    private static readonly TextMapPropagator Propagator = Propagators.DefaultTextMapPropagator;
    private readonly IProducer<string, string> _producer;

    public DlqProducerService(IProducer<string, string> producer)
    {
        _producer = producer;
    }
    
    public async Task SendToDlqAsync(
        string dlqTopic,
        ConsumeResult<string, string> cr,
        Exception exception,
        int retryCount,
        CancellationToken cancellationToken)
    {
        using var producerActivity = ActivitySource.StartActivity(
            OpenTelemetryConstants.PaymentServiceDlqProducerActivity,
            ActivityKind.Producer,
            parentId: null);
        
        if (producerActivity != null)
        {
            producerActivity.SetTag("messaging.system", "kafka");
            producerActivity.SetTag("messaging.destination.name", dlqTopic);
            producerActivity.SetTag("dlq.reason", exception.GetType().Name);
            producerActivity.SetTag("dlq.retry_count", retryCount);
            producerActivity.SetTag("dlq.original_topic", cr.Topic);
            producerActivity.SetTag("dlq.original_partition", cr.Partition.Value);
            producerActivity.SetTag("dlq.original_offset", cr.Offset.Value);
        }

        var headers = GetHeaders(cr, exception, retryCount);

        var message = new Message<string, string>
        {
            Key = cr.Message.Key,
            Value = cr.Message.Value,
            Headers = headers
        };
        
        var result = await _producer.ProduceAsync(dlqTopic, message, cancellationToken);

        producerActivity?.SetTag("messaging.kafka.partition", result.Partition.Value);
        producerActivity?.SetTag("messaging.kafka.offset", result.Offset.Value);

        Console.WriteLine($"[DLQ] Sent to {dlqTopic}, partition={result.Partition}, offset={result.Offset}");
    }

    private Headers GetHeaders(ConsumeResult<string, string> cr, Exception exception, int retryCount)
    {
        var headers = new Headers();
        
        // inject current trace context (the SendToDlq producer activity)
        // this OVERRIDES any upstream traceparent/baggage from the original message,
        // so the DLQ trace points to PaymentService, not to ReservationService.
        var activity = Activity.Current;
        if (activity != null)
        {
            Propagator.Inject(
                new PropagationContext(activity.Context, Baggage.Current),
                headers,
                (carrier, k, v) => carrier.Add(k, Encoding.UTF8.GetBytes(v)));
        }

        // copy original headers EXCEPT traceparent/baggage
        // (they were replaced above with the current PaymentService context)
        if (cr.Message.Headers != null)
        {
            foreach (var header in cr.Message.Headers)
            {
                if (header.Key is "traceparent" or "baggage") continue;
                headers.Add(header.Key, header.GetValueBytes());
            }
        }

        // failure context
        headers.Add("x-error-message", Encoding.UTF8.GetBytes(exception.Message));
        headers.Add("x-error-type", Encoding.UTF8.GetBytes(exception.GetType().Name));
        headers.Add("x-retry-count", Encoding.UTF8.GetBytes(retryCount.ToString()));
        headers.Add("x-failed-at", Encoding.UTF8.GetBytes(DateTime.UtcNow.ToString("O")));

        // origin of the failed message
        headers.Add("x-original-topic", Encoding.UTF8.GetBytes(cr.Topic));
        headers.Add("x-original-partition", Encoding.UTF8.GetBytes(cr.Partition.Value.ToString(CultureInfo.InvariantCulture)));
        headers.Add("x-original-offset", Encoding.UTF8.GetBytes(cr.Offset.Value.ToString(CultureInfo.InvariantCulture)));
        
        return headers;
    }

    public void Dispose() => _producer.Dispose();
}