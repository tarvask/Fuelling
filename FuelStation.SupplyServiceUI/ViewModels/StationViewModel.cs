using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using FuelStation.SupplyServiceUI.Constants;

namespace FuelStation.SupplyServiceUI.ViewModels;

public partial class StationViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan StatusResetDelay = TimeSpan.FromSeconds(10);
    private const string IdleStatus = DeliveryStatuses.NoActive;
    
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    
    [ObservableProperty]
    private string _status = IdleStatus;
    
    private CancellationTokenSource? _statusResetCts;
    
    // use this from any thread — marshals to UI thread and handles reset timer
    public void SetStatus(string status)
    {
        if (Dispatcher.UIThread.CheckAccess())
            ApplyStatus(status);
        else
            Dispatcher.UIThread.Post(() => ApplyStatus(status));
    }

    private void ApplyStatus(string status)
    {
        // cancel pending reset from a previous terminal status
        _statusResetCts?.Cancel();
        _statusResetCts?.Dispose();
        _statusResetCts = null;

        Status = status;

        if (status is DeliveryStatuses.Completed or DeliveryStatuses.Failed)
        {
            _statusResetCts = new CancellationTokenSource();
            _ = ResetStatusAfterDelayAsync(_statusResetCts.Token);
        }
    }

    private async Task ResetStatusAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(StatusResetDelay, ct);
            SetStatus(IdleStatus);
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer status — fine
        }
    }

    public void Dispose()
    {
        _statusResetCts?.Cancel();
        _statusResetCts?.Dispose();
    }
}