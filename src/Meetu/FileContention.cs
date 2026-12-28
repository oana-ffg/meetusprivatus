namespace Meetu;

// Another process can hold a file for a moment: the app reading what a worker replaces, or antivirus and search
// indexing just after a file was used. A short bounded retry absorbs that; persistent contention still fails.
internal static class FileContention
{
    private const int MaximumRetries = 5;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);

    public static void Retry(Action operation) => Retry(operation, Thread.Sleep);

    // The delay seam lets contention tests synchronize with a real reader instead of racing a timer.
    internal static void Retry(Action operation, Action<TimeSpan> delay)
    {
        for (var retry = 0; ; retry++)
        {
            try { operation(); return; }
            catch (Exception exception) when (retry < MaximumRetries && exception is IOException or UnauthorizedAccessException)
            { delay(RetryDelay); }
        }
    }
}
