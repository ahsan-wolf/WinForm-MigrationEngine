using System;
using System.Threading.Tasks;

namespace WebFormsMigrator.Translation;

/// <summary>
/// Executes an operation with a strict retry limit of at most two retries (total 3 attempts).
/// If all retries fail, it never throws or blocks execution: it ignores the exception,
/// logs the failure to the <see cref="ITodoLogger"/>, and returns null/default.
/// </summary>
public static class BoundedRetryPolicy
{
    public const int MaxRetries = 2;

    public static async Task<T?> ExecuteAsync<T>(
        Func<int, Task<T?>> operation,
        string category,
        string targetName,
        string? snippet,
        ITodoLogger? todoLogger = null,
        Action<int, Exception>? onAttemptError = null)
    {
        todoLogger ??= TodoLogger.Instance;
        Exception? lastException = null;

        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            try
            {
                var result = await operation(attempt);
                if (result is not null)
                {
                    return result;
                }
            }
            catch (Exception ex)
            {
                lastException = ex;
                onAttemptError?.Invoke(attempt, ex);
                Console.WriteLine($"      ⚠️ Attempt {attempt + 1}/{MaxRetries + 1} failed for [{targetName}]: {ex.Message}");
            }
        }

        // All retries exhausted (tried initially + retried only twice)
        var reason = lastException != null
            ? $"Failed after {MaxRetries} retries ({lastException.GetType().Name}: {lastException.Message})"
            : $"Failed after {MaxRetries} retries (returned null/invalid response)";

        todoLogger.LogTodo(category, targetName, reason, snippet);
        return default;
    }
}
