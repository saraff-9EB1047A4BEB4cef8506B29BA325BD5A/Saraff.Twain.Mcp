using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using TwainXSession = Saraff.TwainX.TwainX;

namespace Saraff.Twain.Mcp.Twain.TwainX;

internal sealed class TwainXWorker : IAsyncDisposable
{
    private const uint PmRemove = 0x0001;
    private readonly BlockingCollection<Action> _queue = new();
    private readonly object _gate = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private readonly bool _useMessagePump;
    private readonly Func<TwainXSession> _sessionFactory;
    private TwainXSession? _session;
    private bool _stopping;

    public TwainXWorker(Func<TwainXSession> sessionFactory)
    {
        this._sessionFactory = sessionFactory;
        this._useMessagePump = OperatingSystem.IsWindows();
        this._thread = new Thread(this.Run)
        {
            IsBackground = true,
            Name = "Saraff.TwainX acquisition"
        };
        if (OperatingSystem.IsWindows())
        {
            try
            {
                this._thread.SetApartmentState(ApartmentState.STA);
            }
            catch (PlatformNotSupportedException)
            {
            }
        }

        this._thread.Start();
    }

    public Task<T> InvokeAsync<T>(Func<TwainXSession, Task<T>> action, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (this._gate)
        {
            ObjectDisposedException.ThrowIf(this._stopping, this);
            this._queue.Add(() =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var session = this.EnsureSession();
                    var result = action(session).GetAwaiter().GetResult();
                    cancellationToken.ThrowIfCancellationRequested();
                    completion.SetResult(result);
                }
                catch (OperationCanceledException exception)
                {
                    completion.SetCanceled(exception.CancellationToken);
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            });
        }

        return completion.Task;
    }

    public ValueTask DisposeAsync()
    {
        lock (this._gate)
        {
            if (!this._stopping)
            {
                this._stopping = true;
                this._queue.CompleteAdding();
            }
        }

        return new ValueTask(this._stopped.Task);
    }

    internal void PumpMessages()
    {
        if (!this._useMessagePump)
        {
            return;
        }

        while (PeekMessage(out var message, IntPtr.Zero, 0, 0, PmRemove))
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }
    }

    private TwainXSession EnsureSession()
    {
        this._session ??= this._sessionFactory();
        this._session.OpenDSM();
        return this._session;
    }

    private void Run()
    {
        while (!this._queue.IsCompleted)
        {
            if (this._queue.TryTake(out var action, 20))
            {
                action();
            }
            else
            {
                this.PumpMessages();
            }
        }

        Exception? error = null;
        try
        {
            // Disposing the session closes the DSM on this thread.
            this._session?.Dispose();
        }
        catch (Exception exception)
        {
            error = exception;
        }
        finally
        {
            this._session = null;
            // CompleteAdding may still be returning on the disposing thread.
            lock (this._gate)
            {
                this._queue.Dispose();
            }
        }

        if (error is not null)
        {
            this._stopped.SetException(error);
        }
        else
        {
            this._stopped.SetResult();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out Msg message, IntPtr hWnd, uint filterMin, uint filterMax, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Msg message);
}
