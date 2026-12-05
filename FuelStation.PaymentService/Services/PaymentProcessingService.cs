using System.Globalization;
using FuelStation.PaymentService.Models;

namespace FuelStation.PaymentService.Services;

public interface IPaymentProcessingService
{
    void ProcessPayment(FuelingCompletedEvent evt);
    bool Validate(FuelingCompletedEvent fuelingCompletedEvent);
}

public class PaymentProcessingService : IPaymentProcessingService
{
    private readonly Dictionary<string, double> _prices;

    public PaymentProcessingService(Dictionary<string, double> prices)
    {
        _prices = prices;
    }

    // precondition: Validate(evt) == true
    public void ProcessPayment(FuelingCompletedEvent evt)
    {
        var fuelPrice = _prices[evt.FuelType];
        var price = evt.Litres * fuelPrice;
        Console.WriteLine(
            $">>> BILL: station {evt.StationId}, session {evt.SessionId}, " +
            $"{evt.Litres.ToString("F1", CultureInfo.InvariantCulture)}L of {evt.FuelType}. " +
            $"Paid {price.ToString("F1", CultureInfo.InvariantCulture)}.");
    }

    public bool Validate(FuelingCompletedEvent fuelingCompletedEvent)
    {
        return _prices.ContainsKey(fuelingCompletedEvent.FuelType);
    }
}
