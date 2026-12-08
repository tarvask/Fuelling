namespace FuelStation.SupplyServiceUI.Constants;

public static class DeliveryStatuses
{
    public const string Requested = "Requested";
    public const string Scheduled = "Scheduled";
    public const string Arrived = "Unloading in process";
    public const string WaitingForPumps = "WaitingForPumps";
    public const string Completed = "Completed";
    public const string Failed = "Failed";
    public const string NoActive = "No active delivery";
    public const string NoServerAnswer = "No server answer";
}