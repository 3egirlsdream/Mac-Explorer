using System.Runtime.CompilerServices;
using AwAUI.Threading;
using AwAUI.UI;

namespace MacExplorer.PluginUi;

public static class PluginWindows
{
    private static readonly ConditionalWeakTable<Window, StrongBox<bool>> CompletedWindows = new();

    public static async Task<bool> ShowAsync(Func<Window> create, IDispatcher dispatcher, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(dispatcher);

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Window? window = null;
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OpenWindow()
        {
            try
            {
                token.ThrowIfCancellationRequested();
                window = create();
                window.Closed += closed =>
                {
                    var completed = CompletedWindows.TryGetValue(closed, out var flag) && flag.Value;
                    CompletedWindows.Remove(closed);
                    completion.TrySetResult(completed);
                };
                window.Show();
                window.Activate();
                open.TrySetResult();
            }
            catch (OperationCanceledException ex)
            {
                open.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                open.TrySetException(ex);
            }
        }

        if (dispatcher.CheckAccess())
            OpenWindow();
        else
            dispatcher.Post(OpenWindow);

        await open.Task.WaitAsync(token);
        using var registration = token.Register(() => dispatcher.Post(() => window?.Close()));
        return await completion.Task.WaitAsync(token);
    }

    // Set completion before closing; a title-bar close is cancellation.
    public static void Complete(Window window)
    {
        CompletedWindows.AddOrUpdate(window, new StrongBox<bool>(true));
        window.Close(true);
    }
}
