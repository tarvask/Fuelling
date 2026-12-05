using System.Globalization;
using Confluent.Kafka.Admin;
using FuelStation.Shared.Constants;

namespace FuelStation.PaymentService.Services;

public static class PaymentServiceTopics
{
    public static IEnumerable<TopicSpecification> Specs() => new[]
    {
        // consumed topic — ReservationService creates it, but be safe on cold start
        new TopicSpecification
        {
            Name = KafkaTopics.FuellingCompleted,
            NumPartitions = 1,
            ReplicationFactor = 1
        },
        // produced DLQ topic — longer retention, since recovery may be manual
        new TopicSpecification
        {
            Name = KafkaTopics.FuelingCompletedDlq,
            NumPartitions = 1,
            ReplicationFactor = 1,
            Configs = new Dictionary<string, string>
            {
                ["retention.ms"] = TimeSpan.FromDays(30).TotalMilliseconds
                    .ToString("F0", CultureInfo.InvariantCulture),
                ["cleanup.policy"] = "delete"
            }
        }
    };
}