using System.Collections.Concurrent;
using System.Text.Json;
using Fuel;
using FuelStation.ReservationService.Constants;
using FuelStation.ReservationService.Infrastructure;
using FuelStation.ReservationService.Metrics;
using FuelStation.ReservationService.Models;
using FuelStation.ReservationService.Persistence;
using FuelStation.ReservationService.Persistence.Entities;
using FuelStation.Shared.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FuelStation.ReservationService.Services;

public class DeliveryOrchestrator : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IRedisLockProvider _lockProvider;
    private readonly IRedisIdempotencyProvider _idempotencyProvider;
    private readonly IKafkaProducerService _kafka;
    private readonly SimulationConfig _simulationConfig;
    private readonly ILogger<DeliveryOrchestrator> _logger;
    private readonly IHostApplicationLifetime _lifetime;

    private readonly ConcurrentDictionary<string, Task> _activeDeliveries = new();

    public DeliveryOrchestrator(IServiceScopeFactory scopeFactory,
        IRedisLockProvider lockProvider,
        IRedisIdempotencyProvider idempotencyProvider,
        IKafkaProducerService kafka,
        IOptions<SimulationConfig> deliveryOptions, ILogger<DeliveryOrchestrator> logger,
        IHostApplicationLifetime lifetime)
    {
        _scopeFactory = scopeFactory;
        _lockProvider = lockProvider;
        _idempotencyProvider = idempotencyProvider;
        _kafka = kafka;
        _simulationConfig = deliveryOptions.Value;
        _logger = logger;
        _lifetime = lifetime;
    }

    public async Task<StartDeliveryResult> StartDeliveryProcessAsync(string stationId, List<Compartment> compartments, string idempotencyKey)
    {
        if (string.IsNullOrEmpty(idempotencyKey))
            return StartDeliveryResult.Fail(stationId, ErrorCatalog.IdempotencyKeyNotProvidedForDelivering);
        
        var cachedOperationResult = await _idempotencyProvider.GetIdempotencyResultAsync<StartDeliveryResult>(idempotencyKey);
        if (cachedOperationResult != null)
            return cachedOperationResult;

        var keyAcquired = await _idempotencyProvider.TrySetIdempotencyKeyAsync(idempotencyKey);
        if (keyAcquired == false)
        {
            cachedOperationResult = await _idempotencyProvider.WaitForIdempotentResultAsync<StartDeliveryResult>(idempotencyKey);
            return cachedOperationResult ?? StartDeliveryResult.Fail(stationId, ErrorCatalog.IdempotencyConflict);
        }
        
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        
        var stationExists = await db.Stations.AnyAsync(s => s.Id == stationId);
        if (stationExists == false)
            return StartDeliveryResult.Fail(stationId, ErrorCatalog.StationNotFound); 
        
        var session = new DeliverySessionEntity
        {
            Id = $"{Guid.NewGuid()}",
            StationId = stationId,
            Compartments = compartments.Select(c => new DeliveryCompartmentEntity
            {
                Id = $"{Guid.NewGuid()}",
                FuelType = c.FuelType,
                Litres = c.Litres
            }).ToList(),
            Status = DeliverySessionStatus.Scheduled,
            StartedAt = DateTime.UtcNow
        }; 
        db.DeliverySessions.Add(session);
        await db.SaveChangesAsync();
        var deliveryTask = Task.Run(() => ExecuteDeliveryProcess(session.Id, stationId, compartments, _lifetime.ApplicationStopping));
        _activeDeliveries.TryAdd(session.Id, deliveryTask);
        _logger.LogInformation("[Station {StationId}] Delivery {SessionId} started in background", stationId, session.Id);
        var okResult = StartDeliveryResult.Ok(session.Id);
        await _idempotencyProvider.SetIdempotencyResultAsync(idempotencyKey, JsonSerializer.Serialize(okResult));
        return okResult;
    }

    private async Task ExecuteDeliveryProcess(string sessionId, string stationId, List<Compartment> compartments,
        CancellationToken stoppingToken)
    {
        RedisLockToken? stationLock = null;
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        
        try
        {
            _logger.LogInformation("[Station {StationId}] >>> ExecuteDeliveryProcess STARTED for session {SessionId}", stationId, sessionId);
            var sessionEntity = await LoadSessionAsync(db, sessionId, stoppingToken);
            await RunSchedulePhaseAsync(db, sessionEntity, stationId, stoppingToken);
            stationLock = await RunArrivedPhaseAsync(db, sessionEntity, stationId, stoppingToken);
            await RunDrainPhaseAsync(db, sessionEntity, stationId, stoppingToken);
            await RunUnloadPhaseAsync(db, stationId, compartments, stoppingToken);
            await RunCompletionPhaseAsync(db, sessionEntity, stationId, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Delivery {SessionId} cancelled during shutdown", sessionId);
            FuelStationMetrics.Errors.WithLabels(
                stationId,
                OpenTelemetryConstants.Operations.CompleteDelivery,
                ErrorCatalog.DeliveryCancelled.Code).Inc();

            await SaveFailedAsync(db, stationId, sessionId);
        }
        catch (DeliveryException ex)
        {
            _logger.LogError(ex, "Delivery {SessionId} failed: {Code}", sessionId, ex.Error.Code);
            FuelStationMetrics.Errors.WithLabels(
                stationId,
                OpenTelemetryConstants.Operations.CompleteDelivery,
                ex.Error.Code).Inc();

            await SaveFailedAsync(db, stationId, sessionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delivery {SessionId} failed unexpectedly", sessionId);
            FuelStationMetrics.Errors.WithLabels(
                stationId,
                OpenTelemetryConstants.Operations.CompleteDelivery,
                ErrorCatalog.Unknown.Code).Inc();

            await SaveFailedAsync(db, stationId, sessionId);
        }
        finally
        {
            if (stationLock != null)
                await _lockProvider.ReleaseLockAsync(stationLock);
            _activeDeliveries.TryRemove(sessionId, out _);
        }
    }

    private async Task<DeliverySessionEntity> LoadSessionAsync(AppDbContext db, string sessionId,
        CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        return await db.DeliverySessions.FirstOrDefaultAsync(s => s.Id == sessionId, stoppingToken)
            ?? throw new DeliveryException(ErrorCatalog.DeliverySessionNotFound, sessionId);
    }

    private async Task RunSchedulePhaseAsync(AppDbContext db, DeliverySessionEntity sessionEntity, string stationId,
        CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        _logger.LogInformation("[Station {StationId}] Delivery {SessionId} scheduled", stationId, sessionEntity.Id);
        sessionEntity.Status = DeliverySessionStatus.Scheduled;
        await db.SaveChangesAsync(stoppingToken);
        await _kafka.SendDeliveryEvent(stationId, sessionEntity.Id, $"{DeliverySessionStatus.Scheduled}");
        await Task.Delay(GetDeliveryTime(), stoppingToken);
    }

    private async Task<RedisLockToken> RunArrivedPhaseAsync(AppDbContext db, DeliverySessionEntity sessionEntity, string stationId,
        CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        var stationLock = await _lockProvider.TryAcquireLockAsync(
            LockConstants.StationLockKey(stationId), TimeSpan.FromSeconds(LockConstants.StationLockExpireTime))
            ?? throw new DeliveryException(ErrorCatalog.StationClosedForDelivery);

        sessionEntity.Status = DeliverySessionStatus.Arrived;
        await db.SaveChangesAsync(stoppingToken);
        await _kafka.SendDeliveryEvent(stationId, sessionEntity.Id, $"{DeliverySessionStatus.Arrived}");
        _logger.LogInformation(
            "[Station {StationId}] Delivery {SessionId} arrived, station lock acquired",
            stationId, sessionEntity.Id);
        return stationLock;
    }

    private async Task RunDrainPhaseAsync(AppDbContext db, DeliverySessionEntity sessionEntity, string stationId,
        CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        sessionEntity.Status = DeliverySessionStatus.WaitingForPumps;
        await db.SaveChangesAsync(stoppingToken);
        await _kafka.SendDeliveryEvent(stationId, sessionEntity.Id, $"{DeliverySessionStatus.WaitingForPumps}");
        await WaitForPumpsDrainAsync(db, stationId, sessionEntity.Id, stoppingToken);
    }

    private async Task RunUnloadPhaseAsync(AppDbContext db, string stationId, List<Compartment> compartments,
        CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        _logger.LogInformation("[Station {StationId}] Unloading started", stationId);
        await Task.Delay(GetUnloadTime(), stoppingToken);
        await AddFuelAsync(db, stationId, compartments);
    }

    private async Task RunCompletionPhaseAsync(AppDbContext db, DeliverySessionEntity sessionEntity, string stationId,
        CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        sessionEntity.Status = DeliverySessionStatus.Completed;
        sessionEntity.FinishedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
        await _kafka.SendDeliveryEvent(stationId, sessionEntity.Id, $"{DeliverySessionStatus.Completed}");
        FuelStationMetrics.DeliveryCompleted.WithLabels(stationId).Inc();
        var duration = (sessionEntity.FinishedAt.Value - sessionEntity.StartedAt).TotalSeconds;
        FuelStationMetrics.DeliveryDuration.Observe(duration);
    }
    
    private async Task SaveFailedAsync(AppDbContext db, string stationId, string sessionId)
    {
        try
        {
            var session = await db.DeliverySessions.FirstOrDefaultAsync(s => s.Id == sessionId);
            if (session == null) return;

            session.Status = DeliverySessionStatus.Failed;
            session.FinishedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await _kafka.SendDeliveryEvent(stationId, sessionId, $"{DeliverySessionStatus.Failed}");
        }
        catch (Exception exInner)
        {
            _logger.LogError(exInner, "Saving Delivery {SessionId} as Failed was unsuccessful", sessionId);
        }
    }
    
    private async Task WaitForPumpsDrainAsync(AppDbContext db, string stationId, string sessionId, CancellationToken stoppingToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_simulationConfig.DeliveryDrainTimeoutSeconds));

        while (true)
        {
            var hasActiveSessions = await db.FuellingSessions.AnyAsync(
                s => s.StationId == stationId
                     && s.Status != SessionStatus.Completed
                     && s.Status != SessionStatus.Failed,
                stoppingToken);

            if (!hasActiveSessions)
            {
                _logger.LogInformation(
                    "[Station {StationId}] Pumps drained, proceeding to unload for delivery {SessionId}",
                    stationId, sessionId);
                return;
            }

            try
            {
                await Task.Delay(_simulationConfig.DeliveryDrainPollIntervalMs, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                throw new DeliveryException(ErrorCatalog.PumpsDrainTimeout, stationId);
            }
        }
    }

    private async Task AddFuelAsync(AppDbContext db, string stationId, List<Compartment> compartments)
    {
        foreach (var compartment in compartments)
        {
            var tanks = db.Tanks.Where(t => t.StationId == stationId && t.FuelType == compartment.FuelType).ToList();
            if (tanks.Count == 0)
                continue;
                
            var fuelToAddForSingleTank = (decimal)compartment.Litres / tanks.Count;

            foreach (var tank in tanks)
            {
                await UpdateTankVolumeAsync(db, stationId, tank, compartment.FuelType, fuelToAddForSingleTank);
            }
        }
    }

    private async Task UpdateTankVolumeAsync(AppDbContext db, string stationId, TankEntity tank, FuelType fuelType, decimal fuelToAdd)
    {
        RedisLockToken? tankLock = await _lockProvider.TryAcquireLockWithRetryAsync(LockConstants.TankLockKey(tank.Id),
            LockConstants.TankLockExpireTime, _simulationConfig.MaxTankFillRetriesCount, _simulationConfig.TankFillRetryDelayMs);

        if (tankLock == null)
            throw new DeliveryException(ErrorCatalog.TankIsBusy, tank.Id);

        try
        {
            // double-check
            await db.Entry(tank).ReloadAsync();
            var freeSpace = tank.Capacity - tank.CurrentVolume;
            var fuelToAddClamped = Math.Min(fuelToAdd, freeSpace);
            tank.CurrentVolume += fuelToAddClamped;
            await _lockProvider.SetTankVolumeAsync(tank.Id, tank.CurrentVolume);
            FuelStationMetrics.TankVolume.WithLabels(stationId, tank.Id, $"{fuelType}").Set((double)tank.CurrentVolume);
        }
        finally
        {
            await _lockProvider.ReleaseLockAsync(tankLock);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) { }

        // wait for active deliveries to complete
        if (!_activeDeliveries.IsEmpty)
        {
            var activeTasks = _activeDeliveries.Values.ToArray();
            
            try
            {
                await Task.WhenAll(activeTasks);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation(
                    "Background deliveries cancelled during shutdown ({Count})", activeTasks.Length);
            }
        }
    }
    
    private int GetDeliveryTime()
    {
        int minutes = Random.Shared.Next(_simulationConfig.MinDeliveryDurationMinutes, _simulationConfig.MaxDeliveryDurationMinutes);
        return minutes * 60 * 1000 / _simulationConfig.SpeedFactor;
    }

    private int GetUnloadTime()
    {
        int minutes = Random.Shared.Next(_simulationConfig.MinUnloadDurationMinutes, _simulationConfig.MaxUnloadDurationMinutes);
        return minutes * 60 * 1000 / _simulationConfig.SpeedFactor;
    }
}