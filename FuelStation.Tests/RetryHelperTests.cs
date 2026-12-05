using FuelStation.PaymentService.Infrastructure;

namespace FuelStation.Tests;

public class RetryHelperTests
{
    [Fact]
    public async Task SucceedsOnFirstAttempt_ReturnsNull_NoDelay()
    {
        var delays = new List<TimeSpan>();
        int calls = 0;

        //# Act
        var result = await RetryHelper.ExecuteWithRetryAsync(
            _ => { calls++; return Task.CompletedTask; },
            maxRetries: 3,
            stoppingToken: CancellationToken.None,
            delay: (d, _) => { delays.Add(d); return Task.CompletedTask; });

        //# Assert
        Assert.Null(result);
        Assert.Equal(1, calls);
        Assert.Empty(delays);
    }
    
    [Fact]
    public async Task AllAttemptsFail_ReturnsLastException()
    {
        var ex = new InvalidOperationException("Attempt failed");
        int calls = 0;

        //# Act
        var result = await RetryHelper.ExecuteWithRetryAsync(
            _ => { calls++; throw ex; },
            maxRetries: 3,
            stoppingToken: CancellationToken.None,
            delay: (_, _) => Task.CompletedTask);

        //# Assert
        Assert.Same(ex, result);
        Assert.Equal(3, calls);
    }
    
    [Fact]
    public async Task Backoff_Doubles_StartingAt200Ms()
    {
        var delays = new List<TimeSpan>();

        //# Act
        await RetryHelper.ExecuteWithRetryAsync(
            _ => throw new InvalidOperationException("Attempt failed"),
            maxRetries: 3,
            stoppingToken: CancellationToken.None,
            delay: (d, _) => { delays.Add(d); return Task.CompletedTask; });

        //# Assert
        Assert.Equal(
            new[] { TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400) },
            delays);
    }
    
    [Fact]
    public async Task CustomInitialDelay_IsHonored()
    {
        var delays = new List<TimeSpan>();

        //# Act
        await RetryHelper.ExecuteWithRetryAsync(
            _ => throw new InvalidOperationException("Attempt failed"),
            maxRetries: 2,
            stoppingToken: CancellationToken.None,
            initialDelay: TimeSpan.FromSeconds(1),
            delay: (d, _) => { delays.Add(d); return Task.CompletedTask; });

        //# Assert
        Assert.Single(delays);
        Assert.Equal(TimeSpan.FromSeconds(1), delays[0]);
    }
    
    [Fact]
    public async Task SucceedsOnSecondAttempt_NoFurtherCalls()
    {
        int calls = 0;

        //# Act
        var result = await RetryHelper.ExecuteWithRetryAsync(
            _ =>
            {
                calls++;
                if (calls < 2) throw new InvalidOperationException("Attempt failed");
                return Task.CompletedTask;
            },
            maxRetries: 3,
            stoppingToken: CancellationToken.None,
            delay: (_, _) => Task.CompletedTask);

        //# Assert
        Assert.Null(result);
        Assert.Equal(2, calls);
    }
    
    [Fact]
    public async Task OperationCanceled_WithCancelledToken_PropagatesWithoutRetries()
    {
        //# Act
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int calls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RetryHelper.ExecuteWithRetryAsync(
                _ =>
                {
                    calls++;
                    cts.Token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                },
                maxRetries: 3,
                stoppingToken: cts.Token,
                delay: (_, _) => Task.CompletedTask));

        //# Assert
        Assert.Equal(1, calls);
    }
    
    [Fact]
    public async Task CancellationDuringDelay_Propagates()
    {
        using var cts = new CancellationTokenSource();
        int calls = 0;

        //# Act/Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RetryHelper.ExecuteWithRetryAsync(
                _ => { calls++; throw new InvalidOperationException("Attempt failed"); },
                maxRetries: 3,
                stoppingToken: cts.Token,
                delay: (_, ct) =>
                {
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }));

        Assert.Equal(1, calls);
    }
    
    [Fact]
    public async Task OperationCanceled_WithoutTokenCancellation_IsRetried()
    {
        // A spurious OCE not tied to shutdown should be treated as a normal processing error.
        var ex = new OperationCanceledException("transient");
        int calls = 0;

        //# Act
        var result = await RetryHelper.ExecuteWithRetryAsync(
            _ => { calls++; throw ex; },
            maxRetries: 2,
            stoppingToken: CancellationToken.None,
            delay: (_, _) => Task.CompletedTask);

        //# Assert
        Assert.Same(ex, result);
        Assert.Equal(2, calls);
    }
    
    [Fact]
    public async Task PassesStoppingTokenToOperation()
    {
        using var cts = new CancellationTokenSource();
        CancellationToken received = default;

        //# Act
        await RetryHelper.ExecuteWithRetryAsync(
            ct => { received = ct; return Task.CompletedTask; },
            maxRetries: 1,
            stoppingToken: cts.Token,
            delay: (_, _) => Task.CompletedTask);

        //# Assert
        Assert.Equal(cts.Token, received);
    }
    
    [Fact]
    public async Task InvalidMaxRetries_Throws()
    {
        //# Act/Assert
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            RetryHelper.ExecuteWithRetryAsync(
                _ => Task.CompletedTask,
                maxRetries: 0,
                stoppingToken: CancellationToken.None,
                delay: (_, _) => Task.CompletedTask));
    }
}