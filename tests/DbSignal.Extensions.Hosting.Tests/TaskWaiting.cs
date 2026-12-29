namespace DbSignal.Hosting.Tests;

internal static class TaskWaiting
{
    /// <summary>True when the task finishes in time. A task that fails still throws.</summary>
    public static async Task<bool> CompletesWithinAsync(this Task task, TimeSpan patience)
    {
        try
        {
            await task.WaitAsync(patience);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
