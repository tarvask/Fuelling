namespace FuelStation.PaymentService.Infrastructure;

public static class RetryHelper
{
    private const int InitialRetryDelay = 200;
    
    public static async Task<Exception?> ExecuteWithRetryAsync(
        Func<CancellationToken, Task> operation,
        int maxRetries,
        CancellationToken stoppingToken,
        TimeSpan? initialDelay = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (maxRetries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRetries), maxRetries, "Must be greater than zero.");

        delay ??= static (d, ct) => Task.Delay(d, ct);
        var currentDelay = initialDelay ?? TimeSpan.FromMilliseconds(InitialRetryDelay);
        Exception? lastException = null;

        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                await operation(stoppingToken);
                return null;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutdown, not a processing error — do not retry, do not DLQ.
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                Console.WriteLine($"[Retry {attempt + 1}/{maxRetries}] Processing failed: {ex.Message}");

                if (attempt < maxRetries - 1)
                {
                    await delay(currentDelay, stoppingToken);
                    currentDelay *= 2;
                }
            }
        }

        return lastException;
    }
}