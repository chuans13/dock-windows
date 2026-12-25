namespace DockWindows.Services;

/// <summary>
/// Runs COM/Shell-dependent work (such as IShellLinkW or SHCreateItemFromParsingName) on a dedicated background STA thread.
/// </summary>
public static class StaThreadRunner
{
    public static Task<T> RunAsync<T>(Func<CancellationToken, T> work, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (ct.IsCancellationRequested)
        {
            tcs.TrySetCanceled(ct);
            return tcs.Task;
        }

        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                T result = work(ct);
                tcs.TrySetResult(result);
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "DockWindows.STAWorker"
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }
}
