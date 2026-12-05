using Confluent.Kafka.Admin;
using FuelStation.Shared.Constants;

namespace FuelStation.ReservationService.Services;

public static class ReservationServiceTopics
{
    public static IEnumerable<TopicSpecification> Specs() => new[]
    {
        new TopicSpecification
        {
            Name = KafkaTopics.FuellingStarted,
            NumPartitions = 1,
            ReplicationFactor = 1
        },
        // also created in PaymentService - pay attention
        new TopicSpecification
        {
            Name = KafkaTopics.FuellingCompleted,
            NumPartitions = 1,
            ReplicationFactor = 1
        },
        new TopicSpecification
        {
            Name = KafkaTopics.DeliveryEvents,
            NumPartitions = 1,
            ReplicationFactor = 1
        }
    };
}