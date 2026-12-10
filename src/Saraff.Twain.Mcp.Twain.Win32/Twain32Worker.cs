using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Twain32Session = Saraff.Twain.Twain32;

namespace Saraff.Twain.Mcp.Twain.Win32;

internal sealed class Twain32Worker : IAsyncDisposable
{
    private const uint PmRemove = 0x0001;
    private readonly BlockingCollection<Action> _queue = new();
    private readonly object _gate = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private readonly Func<Twain32Session> _sessionFactory;
    private Twain32Session? _session;
    private bool _stopping;

    public Twain32Worker(Func<Twain32Session> sessionFactory)
    {
        this._sessionFactory = sessionFactory;
        this._thread = new Thread(this.Run)
        {
            IsBackground = true,
            Name = "Saraff.Twain32 acquisition"
        };
        this._thread.SetApartmentState(ApartmentState.STA);
        this._thread.Start();
    }

    public Task<T> InvokeAsync<T>(Func<Twain32Session, Task<T>> action, CancellationToken cancellationToken)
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
        while (PeekMessage(out var message, IntPtr.Zero, 0, 0, PmRemove))
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }
    }

    private Twain32Session EnsureSession()
    {
        this._session ??= this._sessionFactory();
        this._session.OpenDSM();
        return this._session;
    }

    internal void CloseSession()
    {
        var session = this._session;
        this._session = null;
        session?.Dispose();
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
            this.CloseSession();
        }
        catch (Exception exception)
        {
            error = exception;
        }
        finally
        {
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
