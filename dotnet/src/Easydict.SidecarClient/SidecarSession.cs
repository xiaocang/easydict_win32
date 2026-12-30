using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using Easydict.SidecarClient.Protocol;

namespace Easydict.SidecarClient;

/// <summary>
/// Holds one long-lived worker client and multiplexes concurrent requests over
/// it. A dead process is replaced at most once per request; both the
/// pre-send (SidecarNotRunningException) and in-flight
/// (SidecarProcessExitedException) exit paths use the same bounded reconnect.
/// Cancellation never spawns a replacement worker.
///
/// Streaming chunks are routed by the request id carried in IpcEvent.Id.
/// Once a chunk has been yielded to the caller, a disconnect ends that stream
/// instead of retrying, so an already-delivered prefix is never concatenated
/// twice.
/// </summary>
public sealed class SidecarSession : IDisposable, IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<SidecarClient>> _factory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, ChannelWriter<string>> _chunkWriters = new();
    private SidecarClient? _client;
    private bool _disposed;

    public SidecarSession(Func<CancellationToken, Task<SidecarClient>> clientFactory)
    {
        _factory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
    }

    public bool HasRunningClient => _client is { IsRunning: true };

    public async Task<T?> SendRequestAsync<T>(
        string method,
        object? parameters = null,
        int timeoutMs = 0,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var client = await GetOrStartAsync(cancellationToken).ConfigureAwait(false);
            string? requestId = null;
            var cancelSent = 0;
            void CancelCurrentRequest()
            {
                CancelRequestIfAssigned(client, ref requestId, ref cancelSent);
            }

            using var cancelRegistration = cancellationToken.Register(CancelCurrentRequest);
            void OnRequestId(string id)
            {
                Volatile.Write(ref requestId, id);
                if (cancellationToken.IsCancellationRequested)
                {
                    CancelCurrentRequest();
                }
            }
            try
            {
                var response = await client.SendRequestAsync(
                    method, parameters, timeoutMs, cancellationToken,
                    OnRequestId).ConfigureAwait(false);
                if (response.IsError)
                {
                    throw new SidecarErrorException(response.Error!);
                }

                return response.Result.HasValue
                    ? response.Result.Value.Deserialize<T>()
                    : default;
            }
            catch (SidecarTimeoutException)
            {
                CancelCurrentRequest();
                throw;
            }
            catch (Exception ex) when (IsRecoverableExit(ex) && attempt == 0 && !cancellationToken.IsCancellationRequested)
            {
                await InvalidateAsync(client).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Send a streaming request and yield chunks routed to that request's id.
    /// The final typed response is awaited before the enumerator completes.
    /// </summary>
    public async IAsyncEnumerable<string> StreamChunksAsync<TResult>(
        string method,
        object? parameters,
        int timeoutMs,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var client = await GetOrStartAsync(cancellationToken).ConfigureAwait(false);
            var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });

            string? requestId = null;
            var cancelSent = 0;
            void CancelCurrentRequest()
            {
                CancelRequestIfAssigned(client, ref requestId, ref cancelSent);
            }

            using var cancelRegistration = cancellationToken.Register(CancelCurrentRequest);
            void OnRequestId(string id)
            {
                _chunkWriters[id] = channel.Writer;
                Volatile.Write(ref requestId, id);
                if (cancellationToken.IsCancellationRequested)
                {
                    CancelCurrentRequest();
                }
            }

            void RemoveChunkWriter()
            {
                var id = Volatile.Read(ref requestId);
                if (id is not null)
                {
                    _chunkWriters.TryRemove(id, out _);
                }
            }

            var requestTask = Task.Run(async () =>
            {
                try
                {
                    var result = await client.SendRequestAsync<TResult>(
                        method, parameters, timeoutMs, cancellationToken, OnRequestId).ConfigureAwait(false);
                    channel.Writer.TryComplete();
                    return result;
                }
                catch (Exception ex)
                {
                    if (ex is SidecarTimeoutException)
                    {
                        CancelCurrentRequest();
                    }

                    channel.Writer.TryComplete(ex);
                    throw;
                }
                finally
                {
                    RemoveChunkWriter();
                }
            }, CancellationToken.None);
            _ = requestTask.ContinueWith(
                t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            var emittedAny = false;
            var retry = false;
            Exception? terminalFailure = null;
            var reachedLoopEnd = false;
            try
            {
                while (true)
                {
                    string? item = null;
                    try
                    {
                        if (!await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            break;
                        }

                        channel.Reader.TryRead(out item);
                    }
                    catch (Exception ex) when (IsRecoverableExit(ex))
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            terminalFailure = new OperationCanceledException(cancellationToken);
                        }
                        else if (!emittedAny && attempt == 0)
                        {
                            retry = true;
                        }
                        else
                        {
                            terminalFailure = ex;
                        }
                        break;
                    }
                    catch (Exception ex)
                    {
                        terminalFailure = ex;
                        break;
                    }

                    if (item is null)
                    {
                        continue;
                    }

                    emittedAny = true;
                    yield return item;
                }
                reachedLoopEnd = true;
            }
            finally
            {
                RemoveChunkWriter();
                if (!reachedLoopEnd)
                {
                    CancelCurrentRequest();
                }
            }

            if (retry)
            {
                await SafeAwait(requestTask).ConfigureAwait(false);
                await InvalidateAsync(client).ConfigureAwait(false);
                continue;
            }

            if (terminalFailure is not null)
            {
                await SafeAwait(requestTask).ConfigureAwait(false);
                ExceptionDispatchInfo.Capture(terminalFailure).Throw();
            }

            try
            {
                await requestTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRecoverableExit(ex) && !emittedAny && attempt == 0 && !cancellationToken.IsCancellationRequested)
            {
                await InvalidateAsync(client).ConfigureAwait(false);
                continue;
            }

            yield break;
        }
    }

    private static void CancelRequestIfAssigned(SidecarClient client, ref string? requestId, ref int cancelSent)
    {
        var id = Volatile.Read(ref requestId);
        if (id is not null && Interlocked.Exchange(ref cancelSent, 1) == 0)
        {
            SendCancelBestEffort(client, id);
        }
    }

    /// <summary>
    /// Tell the current worker to cancel an in-flight request. This never
    /// spawns a replacement worker and ignores transport failures.
    /// </summary>
    private static void SendCancelBestEffort(SidecarClient client, string requestId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await client.SendRequestAsync(
                    WorkerMethods.Cancel,
                    new CancelRequestParams { TargetRequestId = requestId },
                    timeoutMs: 5000,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        });
    }

    private static async Task SafeAwait(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task<SidecarClient> GetOrStartAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_client is { IsRunning: true })
            {
                return _client;
            }

            if (_client is not null)
            {
                var stale = _client;
                _client = null;
                stale.OnEvent -= OnClientEvent;
                try { await stale.DisposeAsync().ConfigureAwait(false); } catch { }
            }

            var client = await _factory(cancellationToken).ConfigureAwait(false);
            client.OnEvent += OnClientEvent;
            _client = client;
            return client;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task InvalidateAsync(SidecarClient client)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_client, client))
            {
                return;
            }

            _client = null;
            client.OnEvent -= OnClientEvent;
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnClientEvent(IpcEvent evt)
    {
        if (evt.Id is null || evt.Data is null)
        {
            return;
        }

        if (evt.Event != LocalAiEvents.Chunk)
        {
            return;
        }

        if (!_chunkWriters.TryGetValue(evt.Id, out var writer))
        {
            return;
        }

        try
        {
            var chunk = evt.Data.Value.Deserialize(WorkerProtocolJsonContext.Default.ChunkEventData);
            if (chunk is not null && !string.IsNullOrEmpty(chunk.Text))
            {
                writer.TryWrite(chunk.Text);
            }
        }
        catch (JsonException)
        {
        }
    }

    internal static bool IsRecoverableExit(Exception ex)
        => ex is SidecarNotRunningException or SidecarProcessExitedException or ObjectDisposedException;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var client = _client;
        _client = null;
        if (client is not null)
        {
            client.OnEvent -= OnClientEvent;
            client.Dispose();
        }
        _gate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        SidecarClient? client;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            client = _client;
            _client = null;
        }
        finally
        {
            _gate.Release();
        }

        if (client is not null)
        {
            client.OnEvent -= OnClientEvent;
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _gate.Dispose();
    }
}
