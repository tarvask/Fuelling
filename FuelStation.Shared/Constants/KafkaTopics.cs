namespace FuelStation.Shared.Constants;

public static class KafkaTopics
{
    public const string FuellingStarted = "fuelling-started";
    public const string FuellingCompleted = "fuelling-completed";
    public const string FuelingCompletedDlq = "fueling-completed.dlq";
    public const string DeliveryEvents = "delivery-events";
}