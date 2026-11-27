#nullable enable
using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Sill.Contracts;

namespace Sill.App.Ipc;

public sealed class SingleInstanceIpcService : IDisposable
{
    private readonly string _mutexName;
    private readonly string _pipeName;
    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _serverCts;
    private Task? _serverLoopTask;
    private bool _disposed;

    public SingleInstanceIpcService(string? customMutexName = null, string? customPipeName = null)
    {
        string rawUser = WindowsIdentity.GetCurrent()?.User?.Value ?? Environment.UserName;
        string safeUser = rawUser.Replace('\\', '_').Replace('/', '_');
        int sessionId = Process.GetCurrentProcess().SessionId;
        _mutexName = customMutexName ?? $@"Local\Sill.SingleInstance.v1.{safeUser}";
        _pipeName = customPipeName ?? $"Sill.Ipc.v1.{sessionId}.{safeUser}";
    }

    public string MutexName => _mutexName;
    public string PipeName => _pipeName;
    public bool IsPrimaryInstance => _ownsMutex;

    public event Action<AppCommand>? CommandReceived;

    public bool TryAcquirePrimaryInstance()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_instanceMutex is not null)
        {
            return _ownsMutex;
        }

        var mutex = new Mutex(initiallyOwned: false, name: _mutexName, createdNew: out bool createdNew);
        if (createdNew)
        {
            _instanceMutex = mutex;
            _ownsMutex = true;
            return true;
        }

        mutex.Dispose();
        _ownsMutex = false;
        return false;
    }

    public void StartPipeServer()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_serverLoopTask is not null)
        {
            return;
        }

        _serverCts = new CancellationTokenSource();
        CancellationToken ct = _serverCts.Token;
        _serverLoopTask = Task.Run(() => RunAcceptLoopAsync(ct), ct);
    }

    public async Task<bool> TrySendCommandAsync(AppCommand command, int timeoutMs = 1500, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeoutCts.CancelAfter(Math.Max(100, timeoutMs));

        try
        {
            await using var client = new NamedPipeClientStream(
                serverName: ".",
                pipeName: _pipeName,
                direction: PipeDirection.Out,
                options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            await client.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
            byte[] payload = PipeCommandProtocol.SerializeToFrame(command);
            await client.WriteAsync(payload, timeoutCts.Token).ConfigureAwait(false);
            await client.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or UnauthorizedAccessException or System.IO.IOException)
        {
            return false;
        }
    }

    private async Task RunAcceptLoopAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    pipeName: _pipeName,
                    direction: PipeDirection.In,
                    maxNumberOfServerInstances: 4,
                    transmissionMode: PipeTransmissionMode.Byte,
                    options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(cancel).ConfigureAwait(false);

                // Process each connected client on its own bounded task so slow writers never stall subsequent accepts.
                NamedPipeServerStream accepted = server;
                server = null;
                _ = HandleClientAsync(accepted, cancel);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                if (!cancel.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(100, cancel).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream clientStream, CancellationToken appCancel)
    {
        await using (clientStream.ConfigureAwait(false))
        {
            using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(appCancel);
            readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

            try
            {
                AppCommand? cmd = await PipeCommandProtocol.ReadBoundedFrameAsync(clientStream, readTimeoutCts.Token).ConfigureAwait(false);
                if (cmd is not null)
                {
                    CommandReceived?.Invoke(cmd);
                }
            }
            catch
            {
                // Ignore malformed or timed-out IPC clients.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        CommandReceived = null;

        if (_serverCts is not null)
        {
            try { _serverCts.Cancel(); } catch { }
            if (_serverLoopTask is not null)
            {
                try { _serverLoopTask.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
            }
            _serverCts.Dispose();
            _serverCts = null;
        }

        if (_instanceMutex is not null)
        {
            _ownsMutex = false;
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }
    }
}
