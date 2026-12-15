namespace LGSTrayPrimitives;
public static class TaskTracking {
    // The collection itself guards both admission and shutdown snapshots. Never await under that lock.
    public static void Track(this ICollection<Task> tasks, Task task, string context, Action<string> log) {
        lock (tasks) tasks.Add(task);
        _ = task.ContinueWith(done => {
            lock (tasks) tasks.Remove(done);
            if (done.Exception is { } failure) log($"{context} failed: {failure.GetBaseException().Message}");
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
    public static async Task DrainAsync(this ICollection<Task> tasks, CancellationToken token = default) {
        while (!token.IsCancellationRequested) {
            Task[] pending;
            lock (tasks) pending = [.. tasks];
            if (pending.Length == 0) return;
            try { await Task.WhenAll(pending).WaitAsync(token).ConfigureAwait(false); }
            catch (Exception) { /* Each fault is observed and logged by Track. */ }
            lock (tasks) { foreach (var task in pending) if (task.IsCompleted) tasks.Remove(task); }
        }
    }
}
