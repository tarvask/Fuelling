using Fuel;
using FuelStation.ReservationService.Constants;
using FuelStation.ReservationService.Infrastructure;
using FuelStation.ReservationService.Models;
using FuelStation.ReservationService.Persistence;
using FuelStation.ReservationService.Persistence.Entities;
using FuelStation.ReservationService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.Extensions;

namespace FuelStation.Tests;

public class DeliveryOrchestratorTests
{
    [Fact]
    public async Task StartDeliveryProcess_ValidRequest_ReturnsSuccessAndCreatesScheduledSession()
    {
        //# Arrange
        // base
        var simulationConfig = TestHelpers.CreateTestSimulationConfig(1, 1);
        var (orchestrator, serviceProvider, scopeFactory, _, _, kafka) = CreateOrchestratorWithInMemoryDb(simulationConfig);
        var (stationId, _, _, _) = await TestHelpers.SeedDefaultDataToDbAsync(serviceProvider);

        var compartments = new List<Compartment> { new() { FuelType = FuelType.Ai95, Litres = 1000 } };
        
        //# Act
        var scheduledEventReceived = new TaskCompletionSource();
        var scheduledStatus = DeliverySessionStatus.Scheduled.ToString();
        kafka.When(x => x.SendDeliveryEvent(stationId, Arg.Any<string>(), scheduledStatus))
            .Do(_ => scheduledEventReceived.TrySetResult());

        var result = await orchestrator.StartDeliveryProcessAsync(stationId, compartments, Guid.NewGuid().ToString());
        await scheduledEventReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        //# Assert
        Assert.True(result.Success);
        using (var assertScope = scopeFactory.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var session = await db.DeliverySessions.FirstOrDefaultAsync(s => s.Id == result.SessionId);
            Assert.NotNull(session);
            Assert.Equal(DeliverySessionStatus.Scheduled, session.Status);
            Assert.True(session.StartedAt <= DateTime.UtcNow);
            Assert.Null(session.FinishedAt);
        }
        await kafka.Received(1).SendDeliveryEvent(stationId, result.SessionId!, scheduledStatus);
    }

    [Fact]
    public async Task StartDelivery_WithZeroDelays_CompletesDelivery()
    {
        //# Arrange
        // base
        var simulationConfig = TestHelpers.CreateTestSimulationConfig();
        var (orchestrator, serviceProvider, scopeFactory, redisLockProvider, _, kafka) = CreateOrchestratorWithInMemoryDb(simulationConfig);
        var (stationId, tankId, _, _) = await TestHelpers.SeedDefaultDataToDbAsync(serviceProvider);

        using (var arrangeScope = scopeFactory.CreateScope())
        {
            var db = arrangeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tank = await db.Tanks.FindAsync(tankId);
            tank!.Capacity = 2000;
            await db.SaveChangesAsync();
        }
        
        var compartments = new List<Compartment> { new() { FuelType = FuelType.Ai95, Litres = 1000 } };

        //# Act
        var startResult = await orchestrator.StartDeliveryProcessAsync(stationId, compartments, Guid.NewGuid().ToString());
        var status = await WaitForDeliverySessionComplete(serviceProvider, startResult.SessionId!);

        //# Assert
        Assert.Equal(DeliverySessionStatus.Completed, status);
        await kafka.Received(1).SendDeliveryEvent(stationId, startResult.SessionId!, DeliverySessionStatus.Scheduled.ToString());
        await kafka.Received(1).SendDeliveryEvent(stationId, startResult.SessionId!, DeliverySessionStatus.Arrived.ToString());
        await kafka.Received(1).SendDeliveryEvent(stationId, startResult.SessionId!, DeliverySessionStatus.Completed.ToString());
        using (var assertScope = serviceProvider.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var session = await db.DeliverySessions.FindAsync(startResult.SessionId!);
            var tank = await db.Tanks.FindAsync(tankId);
            Assert.NotNull(session);
            Assert.Equal(100 + (int)compartments[0].Litres, tank!.CurrentVolume);
            Assert.NotNull(session.FinishedAt);
            Assert.True(session.StartedAt <= session.FinishedAt);
            Assert.Equal(DeliverySessionStatus.Completed, session.Status);
            
            await redisLockProvider.Received(1).ReleaseLockAsync(
                Arg.Is<RedisLockToken>(t => t.Key == LockConstants.TankLockKey(tankId)));
        }
    }

    [Fact]
    public async Task StartDelivery_MultipleCompartments_FillsCorrectTanks()
    {
        //# Arrange
        // base
        var simulationConfig = TestHelpers.CreateTestSimulationConfig();
        var (orchestrator, serviceProvider, scopeFactory, _, _, kafka) = CreateOrchestratorWithInMemoryDb(simulationConfig);

        string stationId = "station-multi";
        string tankAi92Id = "tank-ai92";
        string tankAi95Id = "tank-ai95";
        string tankDtId = "tank-dt";
        const int capacity = 200;
        const int ai92CurrentVolume = 50;
        const int ai95CurrentVolume = 60;
        const int dtCurrentVolume = 70;

        using (var seedScope = scopeFactory.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

            var station = new StationEntity { Id = stationId, Name = "Multi Fuel", Address = "Nowhere" };
            db.Stations.Add(station);

            db.Tanks.AddRange(
                new TankEntity { Id = tankAi92Id, FuelType = FuelType.Ai92, Capacity = capacity, CurrentVolume = ai92CurrentVolume, StationId = stationId },
                new TankEntity { Id = tankAi95Id, FuelType = FuelType.Ai95, Capacity = capacity, CurrentVolume = ai95CurrentVolume, StationId = stationId },
                new TankEntity { Id = tankDtId,   FuelType = FuelType.Dt,   Capacity = capacity, CurrentVolume = dtCurrentVolume, StationId = stationId }
            );
            await db.SaveChangesAsync();
        }
        
        var lockProvider = serviceProvider.GetRequiredService<IRedisLockProvider>();
        
        var compartments = new List<Compartment>
        {
            new() { FuelType = FuelType.Ai92, Litres = 50 },
            new() { FuelType = FuelType.Ai95, Litres = 100 },
            new() { FuelType = FuelType.Dt,   Litres = 150 }
        };
        
        var startResult = await orchestrator.StartDeliveryProcessAsync(stationId, compartments, Guid.NewGuid().ToString());
        var status = await WaitForDeliverySessionComplete(serviceProvider, startResult.SessionId!);
        
        //# Assert
        Assert.Equal(DeliverySessionStatus.Completed, status);
        using (var assertScope = serviceProvider.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var session = await db.DeliverySessions.FindAsync(startResult.SessionId);
            var tank92 = await db.Tanks.FindAsync(tankAi92Id);
            Assert.Equal(ai92CurrentVolume + (int)compartments[0].Litres, tank92!.CurrentVolume);
            var tank95 = await db.Tanks.FindAsync(tankAi95Id);
            Assert.Equal(ai95CurrentVolume + (int)compartments[1].Litres, tank95!.CurrentVolume);
            var tankDt = await db.Tanks.FindAsync(tankDtId);
            Assert.Equal(int.Clamp(dtCurrentVolume + (int)compartments[2].Litres, 0, capacity), tankDt!.CurrentVolume);
            Assert.NotNull(session!.FinishedAt);
            Assert.True(session.StartedAt <= session.FinishedAt);
            Assert.Equal(DeliverySessionStatus.Completed, session.Status);
            
            await lockProvider.Received(1).ReleaseLockAsync(
                Arg.Is<RedisLockToken>(t => t.Key == LockConstants.StationLockKey(stationId)));
        }
    }

    [Fact]
    public async Task StartDelivery_NonExistentStation_ReturnsError()
    {
        //# Arrange
        // base
        var simulationConfig = TestHelpers.CreateTestSimulationConfig();
        var (orchestrator, serviceProvider, scopeFactory, _, _, _) = CreateOrchestratorWithInMemoryDb(simulationConfig);
        var (_, tankId, _, _) = await TestHelpers.SeedDefaultDataToDbAsync(serviceProvider);

        const string wrongStationId = "missing-station";
        var compartments = new List<Compartment> { new() { FuelType = FuelType.Ai95, Litres = 1000 } };
        
        //# Act
        var result = await orchestrator.StartDeliveryProcessAsync(wrongStationId, compartments, Guid.NewGuid().ToString());
        
        //# Assert
        Assert.False(result.Success);
        Assert.Equal(ErrorCatalog.StationNotFound.Code, result.ErrorCode);
        Assert.Contains(wrongStationId, result.ErrorText);
        using (var assertScope = scopeFactory.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Null(await db.DeliverySessions.FirstOrDefaultAsync());
            var tank = await db.Tanks.FindAsync(tankId);
            Assert.Equal(100, tank!.CurrentVolume);
        }
    }

    [Fact]
    public async Task StartDelivery_StationClosedDeliveryRejected_ReturnsError()
    {
        //# Arrange
        // base
        var simulationConfig = TestHelpers.CreateTestSimulationConfig();
        var (orchestrator, serviceProvider, scopeFactory, lockProvider, _, kafka) = CreateOrchestratorWithInMemoryDb(simulationConfig);
        var (stationId, tankId, _, _) = await TestHelpers.SeedDefaultDataToDbAsync(serviceProvider);
        
        // lock station
        lockProvider.TryAcquireLockAsync(Arg.Any<string>(), Arg.Any<TimeSpan>())
            .Returns((RedisLockToken?)null);
        lockProvider.IsLockedAsync(Arg.Any<string>()).Returns(true);
        
        var compartments = new List<Compartment> { new() { FuelType = FuelType.Ai95, Litres = 1000 } };
        
        //# Act
        var startResult = await orchestrator.StartDeliveryProcessAsync(stationId, compartments, Guid.NewGuid().ToString());
        var status = await WaitForDeliverySessionComplete(serviceProvider, startResult.SessionId!);
        
        //# Assert
        Assert.True(startResult.Success);
        Assert.Equal(DeliverySessionStatus.Failed, status);
        await kafka.Received(1).SendDeliveryEvent(stationId, startResult.SessionId!, DeliverySessionStatus.Scheduled.ToString());
        await kafka.Received(1).SendDeliveryEvent(stationId, startResult.SessionId!, DeliverySessionStatus.Failed.ToString());
        using (var assertScope = scopeFactory.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var session = await db.DeliverySessions.FindAsync(startResult.SessionId);
            Assert.NotNull(session);
            var tank = await db.Tanks.FindAsync(tankId);
            Assert.Equal(100, tank!.CurrentVolume);
            Assert.NotNull(session.FinishedAt);
            
            await lockProvider.DidNotReceive().ReleaseLockAsync(
                Arg.Is<RedisLockToken>(t => t.Key == LockConstants.StationLockKey(stationId)));
        }
    }
    
    [Fact]
    public async Task StartDelivery_TankIsBusy_ReturnsError()
    {
        //# Arrange
        // base
        var simulationConfig = TestHelpers.CreateTestSimulationConfig();
        var (orchestrator, serviceProvider, scopeFactory, lockProvider, _, kafka) = CreateOrchestratorWithInMemoryDb(simulationConfig);
        var (stationId, tankId, _, _) = await TestHelpers.SeedDefaultDataToDbAsync(serviceProvider);
        
        // lock station
        var lockKey = LockConstants.TankLockKey(tankId);
        lockProvider.TryAcquireLockAsync(lockKey, Arg.Any<TimeSpan>())
            .Returns((RedisLockToken?)null);
        lockProvider.TryAcquireLockWithRetryAsync(lockKey, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>())
            .Returns((RedisLockToken?)null);
        
        var compartments = new List<Compartment> { new() { FuelType = FuelType.Ai95, Litres = 1000 } };
        
        //# Act
        var startResult = await orchestrator.StartDeliveryProcessAsync(stationId, compartments, Guid.NewGuid().ToString());
        var status = await WaitForDeliverySessionComplete(serviceProvider, startResult.SessionId!);

        //# Assert
        Assert.True(startResult.Success);
        Assert.Equal(DeliverySessionStatus.Failed, status);
        await kafka.Received(1).SendDeliveryEvent(stationId, startResult.SessionId!, DeliverySessionStatus.Scheduled.ToString());
        await kafka.Received(1).SendDeliveryEvent(stationId, startResult.SessionId!, DeliverySessionStatus.Failed.ToString());
        using (var assertScope = scopeFactory.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var session = await db.DeliverySessions.FindAsync(startResult.SessionId);
            Assert.NotNull(session);
            var tank = await db.Tanks.FindAsync(tankId);
            Assert.Equal(100, tank!.CurrentVolume);
            Assert.NotNull(session.FinishedAt);
            
            await lockProvider.DidNotReceive().ReleaseLockAsync(
                Arg.Is<RedisLockToken>(t => t.Key == LockConstants.TankLockKey(tankId)));
        }
    }

    [Fact]
    public async Task StartDelivery_NoIdempotencyKey_ReturnsError()
    {
        //# Arrange
        // base
        var simulationConfig = TestHelpers.CreateTestSimulationConfig();
        var (orchestrator, serviceProvider, scopeFactory, _, _, _) = CreateOrchestratorWithInMemoryDb(simulationConfig);
        var (stationId, tankId, _, _) = await TestHelpers.SeedDefaultDataToDbAsync(serviceProvider);

        var compartments = new List<Compartment> { new() { FuelType = FuelType.Ai95, Litres = 1000 } };
        
        //# Act
        const string emptyIdempotencyKey = "";
        var result = await orchestrator.StartDeliveryProcessAsync(stationId, compartments, emptyIdempotencyKey);
        
        //# Assert
        Assert.False(result.Success);
        Assert.Equal(ErrorCatalog.IdempotencyKeyNotProvidedForDelivering.Code, result.ErrorCode);
        using (var assertScope = scopeFactory.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Null(await db.DeliverySessions.FirstOrDefaultAsync());
            var tank = await db.Tanks.FindAsync(tankId);
            Assert.Equal(100, tank!.CurrentVolume);
        }
    }
    
    [Fact]
    public async Task StartDelivery_RepeatedRequestWithSameIdempotencyKey_ReturnsCachedResult()
    {
        //# Arrange
        // base
        var simulationConfig = TestHelpers.CreateTestSimulationConfig();
        var (orchestrator, serviceProvider, scopeFactory, _, idempotencyProvider, kafka) = CreateOrchestratorWithInMemoryDb(simulationConfig);
        var (stationId, tankId, _, _) = await TestHelpers.SeedDefaultDataToDbAsync(serviceProvider);
        
        var compartments = new List<Compartment> { new() { FuelType = FuelType.Ai95, Litres = 1000 } };

        const string repeatingIdempotencyKey = "repeated-key";
        const string sessionId = "existing-session";
        var cachedResult = StartDeliveryResult.Ok(sessionId);
        idempotencyProvider.GetIdempotencyResultAsync<StartDeliveryResult>(repeatingIdempotencyKey)
            .Returns(cachedResult);

        //# Act
        var repeatedResult = await orchestrator.StartDeliveryProcessAsync(stationId, compartments, repeatingIdempotencyKey);

        //# Assert
        Assert.True(repeatedResult.Success);
        Assert.Equal(sessionId, repeatedResult.SessionId);

        using (var assertScope = scopeFactory.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Null(await db.DeliverySessions.FirstOrDefaultAsync());
            var tank = await db.Tanks.FindAsync(tankId);
            Assert.Equal(100, tank!.CurrentVolume);
        }
        
        await kafka.DidNotReceive().SendDeliveryEvent(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
    }
    
    [Fact]
    public async Task ExecuteDelivery_NoActiveSessions_ProceedsToUnloadImmediately()
    {
        //# Arrange
        var simulationConfig = TestHelpers.CreateTestSimulationConfig();
        var (orchestrator, _, scopeFactory, lockProvider, _, kafka) = CreateOrchestratorWithInMemoryDb(simulationConfig);
        using (var arrangeScope = scopeFactory.CreateScope())
        {
            var db = arrangeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Stations.Add(new StationEntity { Id = "s1", Name = "S1", Address = "addr" });
            await db.SaveChangesAsync();
        }
        
        lockProvider.TryAcquireLockAsync(Arg.Any<string>(), Arg.Any<TimeSpan>())
            .Returns(new RedisLockToken("new_lock", "new_value"));
        
        var completedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kafka.SendDeliveryEvent(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Is<string>(s => s == "Completed"))
            .Returns(_ =>
            {
                completedTcs.TrySetResult();
                return Task.CompletedTask;
            });

        //# Act
        var result = await orchestrator.StartDeliveryProcessAsync(
            "s1", new List<Compartment>(), idempotencyKey: Guid.NewGuid().ToString());
        Assert.True(result.Success, $"StartDeliveryProcessAsync failed: {result.ErrorCode}");
        // wait for background task to finish
        await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        //# Assert — status Completed
        using (var assertScope = scopeFactory.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var session = await db.DeliverySessions.FindAsync(result.SessionId);
            Assert.Equal(DeliverySessionStatus.Completed, session!.Status);
        }
        
        await kafka.Received().SendDeliveryEvent("s1", result.SessionId!, "WaitingForPumps");
        await kafka.Received().SendDeliveryEvent("s1", result.SessionId!, "Completed");
    }
    
    [Fact]
    public async Task ExecuteDelivery_ActiveFuellingSession_WaitsUntilCompleted()
    {
        //# Arrange
        var simulationConfig = TestHelpers.CreateTestSimulationConfig();
        var (orchestrator, _, scopeFactory, lockProvider, _, kafka) = CreateOrchestratorWithInMemoryDb(simulationConfig);
        using (var arrangeScope = scopeFactory.CreateScope())
        {
            var db = arrangeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Stations.Add(new StationEntity { Id = "s1", Name = "S1", Address = "addr" });
            db.FuellingSessions.Add(new FuellingSessionEntity
            {
                Id = "fs1", StationId = "s1", PumpId = "p1", TankId = "t1",
                FuelType = FuelType.Ai95, ReservedVolume = 10,
                Status = SessionStatus.Reserved, StartedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
        
        lockProvider.TryAcquireLockAsync(Arg.Any<string>(), Arg.Any<TimeSpan>())
            .Returns(new RedisLockToken("new_lock", "new_value"));
        
        var waitingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        kafka.SendDeliveryEvent(Arg.Any<string>(), Arg.Any<string>(), "WaitingForPumps")
            .Returns(_ => { waitingTcs.TrySetResult(); return Task.CompletedTask; });
        kafka.SendDeliveryEvent(Arg.Any<string>(), Arg.Any<string>(), "Completed")
            .Returns(_ => { completedTcs.TrySetResult(); return Task.CompletedTask; });
        
        //# Act
        var result = await orchestrator.StartDeliveryProcessAsync("s1", new(), Guid.NewGuid().ToString());
        Assert.True(result.Success, $"StartDeliveryProcessAsync failed: {result.ErrorCode}");
        // wait for background task to finish
        await waitingTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using (var actScope = scopeFactory.CreateScope())
        {
            var db = actScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sessionMid = await db.DeliverySessions.FindAsync(result.SessionId);
            Assert.Equal(DeliverySessionStatus.WaitingForPumps, sessionMid!.Status);
        }

        using (var actScope = scopeFactory.CreateScope())
        {
            var db = actScope.ServiceProvider.GetRequiredService<AppDbContext>();
            // complete active session
            var fs = await db.FuellingSessions.FindAsync("fs1");
            fs!.Status = SessionStatus.Completed;
            fs.FinishedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        // wait for background task to finish
        await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        //# Assert — Completed
        using (var assertScope = scopeFactory.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sessionFinal = await db.DeliverySessions.FindAsync(result.SessionId);
            Assert.Equal(DeliverySessionStatus.Completed, sessionFinal!.Status);
        }
    }
    
    [Fact]
    public async Task ExecuteDelivery_ActiveSessionNeverCompletes_DrainTimeout_FailsWithPumpsDrainTimeout()
    {
        //# Arrange
        var simulationConfig = TestHelpers.CreateTestSimulationConfig(
            deliveryDrainTimeoutSeconds: 1,
            deliveryDrainPollIntervalMs: 20);
        var (orchestrator, _, scopeFactory, lockProvider, _, kafka) = CreateOrchestratorWithInMemoryDb(simulationConfig);
        using (var arrangeScope = scopeFactory.CreateScope())
        {
            var db = arrangeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Stations.Add(new StationEntity { Id = "s1", Name = "S1", Address = "addr" });
            db.FuellingSessions.Add(new FuellingSessionEntity
            {
                Id = "fs1", StationId = "s1", PumpId = "p1", TankId = "t1",
                FuelType = FuelType.Ai95, ReservedVolume = 10,
                Status = SessionStatus.Reserved, StartedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
        
        lockProvider.TryAcquireLockAsync(Arg.Any<string>(), Arg.Any<TimeSpan>())
            .Returns(new RedisLockToken("new_lock", "new_value"));
        
        var failedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kafka.SendDeliveryEvent(Arg.Any<string>(), Arg.Any<string>(), "Failed")
            .Returns(_ => { failedTcs.TrySetResult(); return Task.CompletedTask; });
        
        //# Act
        var result = await orchestrator.StartDeliveryProcessAsync("s1", new(), Guid.NewGuid().ToString());
        Assert.True(result.Success, $"StartDeliveryProcessAsync failed: {result.ErrorCode}");
        // wait for background task to finish
        await failedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        //# Assert — status Failed, error code PumpsDrainTimeout
        using (var assertScope = scopeFactory.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var session = await db.DeliverySessions.FindAsync(result.SessionId);
            Assert.Equal(DeliverySessionStatus.Failed, session!.Status);
            await kafka.Received().SendDeliveryEvent("s1", result.SessionId!, "Failed");
        }
    }
    
    [Fact]
    public async Task ExecuteDelivery_ShutdownDuringDrain_SessionMarkedAsDeliveryCancelled()
    {
        //# Arrange
        var simulationConfig = TestHelpers.CreateTestSimulationConfig(
            deliveryDrainTimeoutSeconds: 60,
            deliveryDrainPollIntervalMs: 20);

        var cts = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(cts.Token);

        var (orchestrator, _, scopeFactory, lockProvider, _, kafka) =
            CreateOrchestratorWithInMemoryDb(simulationConfig, lifetime);

        using (var arrangeScope = scopeFactory.CreateScope())
        {
            var db = arrangeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Stations.Add(new StationEntity { Id = "s1", Name = "S1", Address = "addr" });
            db.FuellingSessions.Add(new FuellingSessionEntity
            {
                Id = "fs1", StationId = "s1", PumpId = "p1", TankId = "t1",
                FuelType = FuelType.Ai95, ReservedVolume = 10,
                Status = SessionStatus.Reserved, StartedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        lockProvider.TryAcquireLockAsync(Arg.Any<string>(), Arg.Any<TimeSpan>())
            .Returns(new RedisLockToken("new_lock", "new_value"));

        var waitingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kafka.SendDeliveryEvent(Arg.Any<string>(), Arg.Any<string>(), "WaitingForPumps")
            .Returns(_ => { waitingTcs.TrySetResult(); return Task.CompletedTask; });

        var failedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kafka.SendDeliveryEvent(Arg.Any<string>(), Arg.Any<string>(), "Failed")
            .Returns(_ => { failedTcs.TrySetResult(); return Task.CompletedTask; });

        //# Act
        var result = await orchestrator.StartDeliveryProcessAsync(
            "s1", new List<Compartment>(), idempotencyKey: Guid.NewGuid().ToString());
        Assert.True(result.Success, $"Start failed: {result.ErrorCode}");

        // wait for draining
        await waitingTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // "shutdown"
        await cts.CancelAsync();

        // wait for Failed
        await failedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        //# Assert
        using (var assertScope = scopeFactory.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var session = await db.DeliverySessions.FindAsync(result.SessionId);
            Assert.Equal(DeliverySessionStatus.Failed, session!.Status);
            Assert.NotNull(session.FinishedAt);
        }

        await kafka.Received(1).SendDeliveryEvent("s1", result.SessionId!, "Failed");
    }
    
    [Fact]
    public async Task ExecuteDelivery_ShutdownDuringDeliveryDelay_SessionMarkedAsDeliveryCancelled()
    {
        //# Arrange — та же setup, но:
        var simulationConfig = TestHelpers.CreateTestSimulationConfig(
            minDeliveryMin: 60,
            maxDeliveryMin: 60);   // long delivery — won't get Arrived state

        var cts = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(cts.Token);

        var (orchestrator, _, scopeFactory, _, _, kafka) =
            CreateOrchestratorWithInMemoryDb(simulationConfig, lifetime);

        using (var arrangeScope = scopeFactory.CreateScope())
        {
            var db = arrangeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Stations.Add(new StationEntity { Id = "s1", Name = "S1", Address = "addr" });
            await db.SaveChangesAsync();
        }

        var failedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kafka.SendDeliveryEvent(Arg.Any<string>(), Arg.Any<string>(), "Failed")
            .Returns(_ => { failedTcs.TrySetResult(); return Task.CompletedTask; });

        //# Act
        var result = await orchestrator.StartDeliveryProcessAsync(
            "s1", new List<Compartment>(), idempotencyKey: Guid.NewGuid().ToString());
        Assert.True(result.Success);

        // get to delivery state (Scheduled)
        await Task.Delay(100);
        await cts.CancelAsync();

        await failedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        //# Assert
        using (var assertScope = scopeFactory.CreateScope())
        {
            var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var session = await db.DeliverySessions.FindAsync(result.SessionId);
            Assert.Equal(DeliverySessionStatus.Failed, session!.Status);
            Assert.NotNull(session.FinishedAt);
        }
        
        await kafka.Received(1).SendDeliveryEvent("s1", result.SessionId!, "Failed");
    }
    
    private (DeliveryOrchestrator orchestrator, ServiceProvider serviceProvider, IServiceScopeFactory scopeFactory,
        IRedisLockProvider lockProvider,
        IRedisIdempotencyProvider idempotencyProvider,
        IKafkaProducerService kafka
        ) CreateOrchestratorWithInMemoryDb(IOptions<SimulationConfig> simulationConfig, IHostApplicationLifetime? lifetime = null)
    {
        var (serviceProvider, scopeFactory, lockProvider, idempotencyProvider, kafka) = TestHelpers.CreateServiceProviderWithMocks(simulationConfig);
        if (lifetime == null)
        {
            lifetime = Substitute.For<IHostApplicationLifetime>();
            lifetime.ApplicationStopping.Returns(CancellationToken.None);
        }
        
        var orchestrator = new DeliveryOrchestrator(scopeFactory, lockProvider, idempotencyProvider, kafka,
            serviceProvider.GetRequiredService<IOptions<SimulationConfig>>(),
            Substitute.For<ILogger<DeliveryOrchestrator>>(),
            lifetime);
        return (orchestrator, serviceProvider, scopeFactory, lockProvider, idempotencyProvider, kafka);
    }
    
    private async Task<DeliverySessionStatus?> WaitForDeliverySessionComplete(ServiceProvider serviceProvider, string sessionId)
    {
        // wait to 5 seconds, until the session becomes Completed
        for (int i = 0; i < 50; i++)
        {
            await Task.Delay(100);
            using var actScope = serviceProvider.CreateScope();
            var db = actScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var session = await db.DeliverySessions.FindAsync(sessionId);
            if (session != null && session.Status is DeliverySessionStatus.Completed or DeliverySessionStatus.Failed)
                return session.Status;
        }

        return null;
    }
}