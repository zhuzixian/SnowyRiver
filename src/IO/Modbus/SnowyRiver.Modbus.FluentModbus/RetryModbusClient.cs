using FluentModbus;
using Nito.AsyncEx;
using Polly.Retry;
using SnowyRiver.AsyncEx;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SnowyRiver.Modbus.FluentModbus;

public abstract class RetryModbusClient(
    ITimeoutProvider timeoutProvider,
    ModbusClient client, 
    AsyncRetryPolicy retryPolicy):IModbusClient
{
    private const int MaxRegisterReadQuantity = 125;
    private const int MaxRegisterWriteQuantity = 123;
    private const int MaxWriteQuantityInReadWriteRequest = 121;
    private const int MaxCoilWriteQuantity = 1968;
    private const long MaxAccessDelayTicks = (uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond;

    private readonly object _accessTimingLock = new();
    private DateTime _lastAccessTime = DateTime.MinValue;
    private TimeSpan _minAccessIntervalTime = TimeSpan.MinValue;
    private long _lastAccessTimestamp;
    private TimeSpan _elapsedAtLastAccessUpdate;
    private TaskCompletionSource? _accessTimingChanged;

    public DateTime LastAccessTime
    {
        get
        {
            lock (_accessTimingLock)
            {
                return _lastAccessTime;
            }
        }
        protected set => SetLastAccessTime(value);
    }

    public TimeSpan MinAccessIntervalTime
    {
        get
        {
            lock (_accessTimingLock)
            {
                return _minAccessIntervalTime;
            }
        }
        set
        {
            lock (_accessTimingLock)
            {
                if (_minAccessIntervalTime == value)
                {
                    return;
                }

                _minAccessIntervalTime = value;
                NotifyAccessTimingChanged();
            }
        }
    }

    protected readonly AsyncLock AsyncLocker = new();
    private readonly AsyncLock _requestOrder = new();
    private readonly object _connectionGate = new();
    private readonly AsyncLocal<ModbusRetryPolicies.RequestContext?> _retryContext = new();
    private readonly AsyncLocal<CallbackScope?> _callbackScope = new();
    private ConnectionScope _connection = new();
    private bool _connectionWasClosed;
    private int _pendingTransportCloses;

    private protected virtual bool InterruptTransportOnClose => false;

    private protected virtual bool DelayReconnectUntilRetry => false;

    private protected virtual Task<TResult> ExecuteTransportAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation, CancellationToken token, Action? onSend) => operation(token);

    protected void ThrowIfReconnectCanceled() => _retryContext.Value?.ThrowIfCancellationRequested();

    private protected CancellationToken ReconnectCancellationToken => _retryContext.Value?.CancellationToken ?? default;

    protected void MarkConnectionOpen()
    {
        ConnectionScope disconnectedRequests;
        Task cancellation;
        lock (_connectionGate)
        {
            if (!_connectionWasClosed)
                return;

            disconnectedRequests = _connection;
            cancellation = disconnectedRequests.CancelAsync();
            _connection = new ConnectionScope();
            _connectionWasClosed = false;
        }

        // Operations still queued from the closed interval belong to the previous scope.
        using (disconnectedRequests)
        {
            cancellation.GetAwaiter().GetResult();
        }
    }

    protected void CloseConnection(Action closeTransport)
    {
        ThrowIfInsideCallback();
        var interruptTransport = InterruptTransportOnClose;
        if (interruptTransport)
        {
            lock (_connectionGate)
            {
                _pendingTransportCloses++;
                // The in-flight request can hold the lock while waiting for the peer.
                _ = _connection.CancelAsync();
            }
        }

        ConnectionScope? closedConnection = null;
        Task? cancellation = null;
        try
        {
            using var connectionLock = AsyncLocker.Lock();
            lock (_connectionGate)
            {
                closedConnection = _connection;
                _connection = new ConnectionScope();
                _connectionWasClosed = true;
                // Mark the token as canceled before releasing the transport lock.
                cancellation = closedConnection.CancelAsync();
            }

            closeTransport();
        }
        finally
        {
            try
            {
                using (closedConnection)
                {
                    cancellation?.GetAwaiter().GetResult();
                }
            }
            finally
            {
                if (interruptTransport)
                {
                    lock (_connectionGate)
                    {
                        _pendingTransportCloses--;
                    }
                }
            }
        }
    }

    private CancellationTokenSource LinkConnectionCancellation(CancellationToken callerToken,
        out CancellationToken connectionToken, out bool canRetry)
    {
        callerToken.ThrowIfCancellationRequested();
        lock (_connectionGate)
        {
            if (_pendingTransportCloses > 0)
                throw new OperationCanceledException("The Modbus connection is closing.", new CancellationToken(canceled: true));

            connectionToken = _connection.Token;
            canRetry = !_connectionWasClosed;
            return CancellationTokenSource.CreateLinkedTokenSource(callerToken, connectionToken);
        }
    }

    /// <summary>Optional retry policy for writes that the caller has verified can be repeated safely.</summary>
    public AsyncRetryPolicy? WriteRetryPolicy { get; init; }

    /// <summary>Optional retry policy for raw callbacks that the caller has verified can be repeated safely.</summary>
    public AsyncRetryPolicy? CallbackRetryPolicy { get; init; }

    protected void ThrowIfInsideCallback()
    {
        if (_callbackScope.Value is { IsActive: true })
            throw new InvalidOperationException("A Modbus callback cannot invoke operations on the same client.");
    }

    private protected IDisposable EnterCallback()
    {
        var scope = new CallbackScope(_callbackScope);
        _callbackScope.Value = scope;
        return scope;
    }

    public Task ExecuteAsync(Func<CancellationToken, Task> action, 
        bool isUpdateLastAccessTime = false,
        CancellationToken cancellationToken = default)
    {
        return ExecuteCoreAsync<object?>(async ct =>
        {
            await action(ct).ConfigureAwait(false);
            return null;
        }, CallbackRetryPolicy, isUpdateLastAccessTime, cancellationToken);
    }

    protected Task<TResult> ExecuteAsync<TResult>(Func<CancellationToken, Task<TResult>> task,
        bool isUpdateLastAccessTime = true,
        CancellationToken cancellationToken = default)
    {
        return ExecuteCoreAsync(task, CallbackRetryPolicy, isUpdateLastAccessTime, cancellationToken);
    }

    private Task<TResult> ExecuteReadAsync<TResult>(Func<CancellationToken, Task<TResult>> task,
        CancellationToken cancellationToken) =>
        ExecuteCoreAsync(task, retryPolicy, isUpdateLastAccessTime: true, cancellationToken, RequestKind.Read);

    private Task ExecuteWriteAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
        => ExecuteWriteAsync<object?>(async token =>
        {
            await action(token).ConfigureAwait(false);
            return null;
        }, cancellationToken);

    private async Task<TResult> ExecuteWriteAsync<TResult>(Func<CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteCoreAsync(action, WriteRetryPolicy, isUpdateLastAccessTime: true, cancellationToken, RequestKind.Write)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not ModbusWriteOutcomeUnknownException &&
            ModbusRetryPolicies.IsRetryableTransportException(ex))
        {
            throw new ModbusWriteOutcomeUnknownException(ex);
        }
    }

    private async Task<TResult> ExecuteCoreAsync<TResult>(Func<CancellationToken, Task<TResult>> task,
        AsyncRetryPolicy? operationPolicy,
        bool isUpdateLastAccessTime,
        CancellationToken callerToken,
        RequestKind kind = RequestKind.Callback)
    {
        ThrowIfInsideCallback();
        using var requestCancellation = LinkConnectionCancellation(callerToken, out var connectionToken, out var canRetry);
        var cancellationToken = requestCancellation.Token;
        var writeMayHaveBeenSent = false;
        Action? onSend = kind == RequestKind.Write ? () => writeMayHaveBeenSent = true : null;
        try
        {
            // Connection callbacks can take the transport lock between attempts.
            using var request = await _requestOrder.LockAsync(cancellationToken).ConfigureAwait(false);
            if (operationPolicy is null || !canRetry)
                return await ExecuteOnceAsync(cancellationToken).ConfigureAwait(false);

            // A reconnect callback may wait for the transport lock while Close is running.
            var context = new ModbusRetryPolicies.RequestContext(cancellationToken, connectionToken, DelayReconnectUntilRetry);
            _retryContext.Value = context;
            return await operationPolicy.ExecuteAsync((_, token) =>
            {
                context.ReconnectIfScheduled();
                return ExecuteOnceAsync(token);
            }, context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (writeMayHaveBeenSent && cancellationToken.IsCancellationRequested &&
            (ex is OperationCanceledException || ModbusRetryPolicies.IsRetryableTransportException(ex)))
        {
            throw new ModbusWriteOutcomeUnknownException(ex);
        }
        catch (OperationCanceledException ex) when (callerToken.IsCancellationRequested && ex.CancellationToken != callerToken)
        {
            throw new OperationCanceledException(ex.Message, ex.InnerException, callerToken);
        }

        Task<TResult> ExecuteOnceAsync(CancellationToken token)
            => Executor.ExecuteAsync(AsyncLocker, ExecuteAttemptAsync, token);

        async Task<TResult> ExecuteAttemptAsync()
        {
            connectionToken.ThrowIfCancellationRequested();
            await WaitingMinAccessIntervalTimeAsync(cancellationToken).ConfigureAwait(false);

            var timeout = timeoutProvider.Timeout;
            using var timeoutSource = timeout > TimeSpan.Zero
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            timeoutSource?.CancelAfter(timeout);

            try
            {
                var attemptToken = timeoutSource?.Token ?? (InterruptTransportOnClose ? cancellationToken : callerToken);
                if (kind != RequestKind.Callback)
                    return await ExecuteTransportAsync(task, attemptToken, onSend).ConfigureAwait(false);

                using var callback = EnterCallback();
                return await task(attemptToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (
                timeoutSource is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"The Modbus operation did not complete within the specified timeout of {timeout}.", ex);
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested &&
                ModbusRetryPolicies.IsRetryableTransportException(ex))
            {
                throw new OperationCanceledException("The Modbus operation was canceled.", ex, cancellationToken);
            }
            finally
            {
                if (isUpdateLastAccessTime)
                {
                    SetLastAccessTime(DateTime.Now, TimeSpan.Zero);
                }
            }
        }
    }

    private sealed class CallbackScope(AsyncLocal<CallbackScope?> ambient) : IDisposable
    {
        private volatile bool _isActive = true;
        public bool IsActive => _isActive;

        public void Dispose()
        {
            // Tasks started by a callback can still carry its captured context after the callback returns.
            _isActive = false;
            ambient.Value = null;
        }
    }

    private enum RequestKind
    {
        Callback,
        Read,
        Write
    }

    private sealed class ConnectionScope : IDisposable
    {
        private readonly CancellationTokenSource _source = new();
        private Task? _cancellation;

        public CancellationToken Token => _source.Token;

        // The connection gate serializes cancellation, including repeated closes.
        public Task CancelAsync() => _cancellation ??= _source.CancelAsync();

        public void Dispose() => _source.Dispose();
    }

    protected async Task WaitingMinAccessIntervalTimeAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TimeSpan delay;
            Task timingChanged;
            lock (_accessTimingLock)
            {
                if (_minAccessIntervalTime <= TimeSpan.Zero || _lastAccessTime == DateTime.MinValue)
                {
                    return;
                }

                var elapsedTicks = (Int128)_elapsedAtLastAccessUpdate.Ticks +
                    Stopwatch.GetElapsedTime(_lastAccessTimestamp).Ticks;
                var remainingTicks = _minAccessIntervalTime.Ticks - elapsedTicks;
                if (remainingTicks <= 0)
                {
                    return;
                }

                // Cap each timer and round up to avoid a synchronous delay for fractional milliseconds.
                var delayTicks = (long)Int128.Min(remainingTicks, MaxAccessDelayTicks);
                delay = TimeSpan.FromMilliseconds(
                    (delayTicks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond);
                timingChanged = (_accessTimingChanged ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var timer = Task.Delay(delay, delayCancellation.Token);
            if (await Task.WhenAny(timer, timingChanged).ConfigureAwait(false) == timingChanged)
            {
                delayCancellation.Cancel();
            }
        }
    }

    private void SetLastAccessTime(DateTime value, TimeSpan? elapsedAtUpdate = null)
    {
        lock (_accessTimingLock)
        {
            _lastAccessTime = value;
            _lastAccessTimestamp = Stopwatch.GetTimestamp();
            _elapsedAtLastAccessUpdate = elapsedAtUpdate ?? DateTime.Now - value;
            NotifyAccessTimingChanged();
        }
    }

    private void NotifyAccessTimingChanged()
    {
        _accessTimingChanged?.TrySetResult();
        _accessTimingChanged = null;
    }

    public abstract void Connect();
    public abstract void Close();

    public virtual bool IsConnected => client.IsConnected;

    public virtual Task<T[]> ReadHoldingRegistersAsync<T>(int unitIdentifier, int startingAddress, int count,
        CancellationToken cancellationToken = default) where T : unmanaged
    {
        return ReadRegisterValuesAsync<T>(unitIdentifier, startingAddress, count, inputRegisters: false, cancellationToken);
    }

    public virtual async Task<byte[]> ReadHoldingRegistersAsync(byte unitIdentifier, ushort startingAddress,
        ushort quantity, CancellationToken cancellationToken = default)
    {
        var expectedLength = GetRegisterResponseByteCount(quantity);
        ValidateAddressRange(startingAddress, quantity);
        return await ExecuteReadAsync(async ct =>
        {
            var data = await client.ReadHoldingRegistersAsync(unitIdentifier, startingAddress, quantity, ct).ConfigureAwait(false);
            ValidateResponseByteCount(data.Length, expectedLength);
            return data.ToArray();
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public virtual async Task WriteMultipleRegistersAsync<T>(int unitIdentifier, int startingAddress, T[] dataset,
        CancellationToken cancellationToken = default) where T : unmanaged
    {
        var quantity = GetRegisterWriteQuantity(dataset, MaxRegisterWriteQuantity);
        ValidateAddressRange(startingAddress, quantity);

        var elementSize = GetRegisterWriteElementSize<T>();
        var writeValues = (T[])dataset.Clone();
        // Use same-width integers to keep FluentModbus byte order conversion aligned with the actual data.
        // Keep the snapshot intact because FluentModbus converts each attempt's array in place.
        await ExecuteWriteAsync(ct => elementSize switch
        {
            sizeof(byte) => client.WriteMultipleRegistersAsync(unitIdentifier, startingAddress,
                MemoryMarshal.AsBytes(writeValues.AsSpan()).ToArray(), ct),
            sizeof(ushort) => client.WriteMultipleRegistersAsync(unitIdentifier, startingAddress,
                MemoryMarshal.Cast<T, ushort>(writeValues.AsSpan()).ToArray(), ct),
            sizeof(uint) => client.WriteMultipleRegistersAsync(unitIdentifier, startingAddress,
                MemoryMarshal.Cast<T, uint>(writeValues.AsSpan()).ToArray(), ct),
            sizeof(ulong) => client.WriteMultipleRegistersAsync(unitIdentifier, startingAddress,
                MemoryMarshal.Cast<T, ulong>(writeValues.AsSpan()).ToArray(), ct),
            _ => client.WriteMultipleRegistersAsync(unitIdentifier, startingAddress, (T[])writeValues.Clone(), ct)
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public virtual async Task WriteMultipleRegistersAsync(byte unitIdentifier, ushort startingAddress, byte[] dataset,
        CancellationToken cancellationToken = default)
    {
        var quantity = GetRegisterWriteQuantity(dataset, MaxRegisterWriteQuantity);
        ValidateAddressRange(startingAddress, quantity);

        var writeValues = (byte[])dataset.Clone();
        await ExecuteWriteAsync(ct => client.WriteMultipleRegistersAsync(unitIdentifier, startingAddress, writeValues, ct),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public virtual async Task<Memory<byte>> ReadCoilsAsync(int unitIdentifier, int startingAddress, int quantity,
        CancellationToken cancellationToken = default)
    {
        var expectedLength = GetPackedBitResponseLength(quantity);
        ValidateAddressRange(startingAddress, quantity);
        return await ExecuteReadAsync<Memory<byte>>(async ct =>
        {
            var data = await client.ReadCoilsAsync(unitIdentifier, startingAddress, quantity, ct).ConfigureAwait(false);
            ValidateResponseByteCount(data.Length, expectedLength);
            return data.ToArray();
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public virtual async Task<byte[]> ReadDiscreteInputsAsync(int unitIdentifier, int startingAddress, int quantity,
        CancellationToken cancellationToken = default)
    {
        var expectedLength = GetPackedBitResponseLength(quantity);
        ValidateAddressRange(startingAddress, quantity);
        return await ExecuteReadAsync(async ct =>
        {
            var data = await client.ReadDiscreteInputsAsync(unitIdentifier, startingAddress, quantity, ct).ConfigureAwait(false);
            ValidateResponseByteCount(data.Length, expectedLength);
            return data.ToArray();
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public virtual Task<T[]> ReadInputRegistersAsync<T>(int unitIdentifier, int startingAddress, int count,
        CancellationToken cancellationToken = default) where T : unmanaged
    {
        return ReadRegisterValuesAsync<T>(unitIdentifier, startingAddress, count, inputRegisters: true, cancellationToken);
    }

    private async Task<T[]> ReadRegisterValuesAsync<T>(int unitIdentifier, int startingAddress, int count,
        bool inputRegisters, CancellationToken cancellationToken) where T : unmanaged
    {
        var (quantity, elementSize) = ValidateRegisterReadCount<T>(count);
        ValidateAddressRange(startingAddress, quantity);

        async Task<T[]> ReadAsync<TValue>(CancellationToken token) where TValue : unmanaged
        {
            var data = await (inputRegisters
                ? client.ReadInputRegistersAsync<TValue>(unitIdentifier, startingAddress, count, token)
                : client.ReadHoldingRegistersAsync<TValue>(unitIdentifier, startingAddress, count, token)).ConfigureAwait(false);
            ValidateRegisterValueCount(data.Length, count);
            return MemoryMarshal.Cast<TValue, T>(data.Span).ToArray();
        }

        return await ExecuteReadAsync(ct => elementSize switch
        {
            sizeof(byte) => ReadAsync<byte>(ct),
            sizeof(ushort) => ReadAsync<ushort>(ct),
            sizeof(uint) => ReadAsync<uint>(ct),
            sizeof(ulong) => ReadAsync<ulong>(ct),
            _ => ReadAsync<T>(ct)
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public virtual async Task<byte[]> ReadInputRegistersAsync(byte unitIdentifier, ushort startingAddress,
        ushort quantity, CancellationToken cancellationToken = default)
    {
        var expectedLength = GetRegisterResponseByteCount(quantity);
        ValidateAddressRange(startingAddress, quantity);
        return await ExecuteReadAsync(async ct =>
        {
            var data = await client.ReadInputRegistersAsync(unitIdentifier, startingAddress, quantity, ct).ConfigureAwait(false);
            ValidateResponseByteCount(data.Length, expectedLength);
            return data.ToArray();
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public virtual Task WriteSingleCoilAsync(int unitIdentifier, int registerAddress, bool value,
        CancellationToken cancellationToken = default)
    {
        return ExecuteWriteAsync(ct =>
            client.WriteSingleCoilAsync(unitIdentifier, registerAddress, value, ct),
            cancellationToken: cancellationToken);
    }

    public virtual Task WriteSingleRegisterAsync(int unitIdentifier, int registerAddress, short value,
        CancellationToken cancellationToken = default)
    {
        return ExecuteWriteAsync(ct =>
            client.WriteSingleRegisterAsync(unitIdentifier, registerAddress, value, ct),
            cancellationToken: cancellationToken);
    }

    public virtual Task WriteSingleRegisterAsync(int unitIdentifier, int registerAddress, ushort value,
        CancellationToken cancellationToken = default)
    {
        return ExecuteWriteAsync(ct =>
            client.WriteSingleRegisterAsync(unitIdentifier, registerAddress, value, ct),
            cancellationToken: cancellationToken);
    }

    public virtual async Task WriteSingleRegisterAsync(byte unitIdentifier, ushort registerAddress, byte[] value,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfNotEqual(value.Length, sizeof(ushort), nameof(value));

        var writeValue = (byte[])value.Clone();
        await ExecuteWriteAsync(ct => client.WriteSingleRegisterAsync(unitIdentifier, registerAddress, writeValue, ct),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public virtual async Task WriteMultipleCoilsAsync(int unitIdentifier, int startingAddress, bool[] values,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length is < 1 or > MaxCoilWriteQuantity)
        {
            throw new ArgumentOutOfRangeException(nameof(values), values.Length,
                $"The number of coils must be between 1 and {MaxCoilWriteQuantity}.");
        }
        ValidateAddressRange(startingAddress, values.Length);

        // Capture the requested coil states before waiting for the client lock or retrying.
        var writeValues = (bool[])values.Clone();
        await ExecuteWriteAsync(ct => client.WriteMultipleCoilsAsync(unitIdentifier, startingAddress, writeValues, ct),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public virtual async Task<TRead[]> ReadWriteMultipleRegistersAsync<TRead, TWrite>(int unitIdentifier,
        int readStartingAddress, int readCount, int writeStartingAddress, TWrite[] dataset,
        CancellationToken cancellationToken = default) where TRead : unmanaged
        where TWrite : unmanaged
    {
        var (readQuantity, readElementSize) = ValidateRegisterReadCount<TRead>(readCount);
        ValidateAddressRange(readStartingAddress, readQuantity);
        var writeQuantity = GetRegisterWriteQuantity(dataset, MaxWriteQuantityInReadWriteRequest);
        ValidateAddressRange(writeStartingAddress, writeQuantity);

        var writeElementSize = GetRegisterWriteElementSize<TWrite>();
        var writeValues = (TWrite[])dataset.Clone();
        async Task<TRead[]> ReadAsync<TValue>(CancellationToken token) where TValue : unmanaged
        {
            Task<Memory<TValue>> SendAsync<TPayload>(TPayload[] payload) where TPayload : unmanaged
            {
                return client.ReadWriteMultipleRegistersAsync<TValue, TPayload>(unitIdentifier, readStartingAddress,
                    readCount, writeStartingAddress, payload, token);
            }

            var response = await (writeElementSize switch
            {
                sizeof(byte) => SendAsync(MemoryMarshal.AsBytes(writeValues.AsSpan()).ToArray()),
                sizeof(ushort) => SendAsync(MemoryMarshal.Cast<TWrite, ushort>(writeValues.AsSpan()).ToArray()),
                sizeof(uint) => SendAsync(MemoryMarshal.Cast<TWrite, uint>(writeValues.AsSpan()).ToArray()),
                sizeof(ulong) => SendAsync(MemoryMarshal.Cast<TWrite, ulong>(writeValues.AsSpan()).ToArray()),
                _ => SendAsync((TWrite[])writeValues.Clone())
            }).ConfigureAwait(false);
            return MemoryMarshal.Cast<TValue, TRead>(response.Span).ToArray();
        }

        var values = await ExecuteWriteAsync(ct => readElementSize switch
        {
            sizeof(byte) => ReadAsync<byte>(ct),
            sizeof(ushort) => ReadAsync<ushort>(ct),
            sizeof(uint) => ReadAsync<uint>(ct),
            sizeof(ulong) => ReadAsync<ulong>(ct),
            _ => ReadAsync<TRead>(ct)
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        // The write may have succeeded, so response validation runs after the retry policy.
        ValidateRegisterValueCount(values.Length, readCount);
        return values;
    }

    public virtual async Task<byte[]> ReadWriteMultipleRegistersAsync(byte unitIdentifier, ushort readStartingAddress,
        ushort readQuantity, ushort writeStartingAddress, byte[] dataset, CancellationToken cancellationToken = default)
    {
        var expectedLength = GetRegisterResponseByteCount(readQuantity);
        ValidateAddressRange(readStartingAddress, readQuantity);
        var writeQuantity = GetRegisterWriteQuantity(dataset, MaxWriteQuantityInReadWriteRequest);
        ValidateAddressRange(writeStartingAddress, writeQuantity);

        var writeValues = (byte[])dataset.Clone();
        var data = await ExecuteWriteAsync(async ct =>
        {
            var response = await client.ReadWriteMultipleRegistersAsync(unitIdentifier, readStartingAddress,
                readQuantity, writeStartingAddress, writeValues, ct).ConfigureAwait(false);
            return response.ToArray();
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        ValidateResponseByteCount(data.Length, expectedLength);
        return data;
    }

    public async Task<bool[]> ReadCoilsAsBoolArrayAsync(int unitIdentifier, int startingAddress, int quantity, CancellationToken cancellationToken)
    {
        var expectedLength = GetPackedBitResponseLength(quantity);
        ValidateAddressRange(startingAddress, quantity);
        var bytes = await ReadCoilsAsync(unitIdentifier, startingAddress, quantity, cancellationToken).ConfigureAwait(false);
        ValidateResponseByteCount(bytes.Length, expectedLength);

        var values = new bool[quantity];
        var data = bytes.Span;
        for (var i = 0; i < quantity; i++)
        {
            values[i] = (data[i / 8] & (1 << (i % 8))) != 0;
        }

        return values;
    }

    private static int GetPackedBitResponseLength(int quantity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(quantity, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quantity, 2000);
        return (quantity + 7) / 8;
    }

    private static int GetRegisterResponseByteCount(int quantity,
        [CallerArgumentExpression(nameof(quantity))] string? parameterName = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(quantity, 1, parameterName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quantity, MaxRegisterReadQuantity, parameterName);
        return quantity * sizeof(ushort);
    }

    private static (int Quantity, int ElementSize) ValidateRegisterReadCount<T>(int count,
        [CallerArgumentExpression(nameof(count))] string? parameterName = null) where T : unmanaged
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1, parameterName);
        var elementSize = Unsafe.SizeOf<T>();
        var byteCount = (long)count * elementSize;
        if (byteCount % sizeof(ushort) != 0 || byteCount > MaxRegisterReadQuantity * sizeof(ushort))
        {
            throw new ArgumentOutOfRangeException(parameterName, count,
                $"The requested values must occupy 1 to {MaxRegisterReadQuantity} whole Modbus registers.");
        }

        ValidateRegisterElementLayout<T>(elementSize);
        return ((int)(byteCount / sizeof(ushort)), elementSize);
    }

    private static int GetRegisterWriteQuantity<T>(T[] dataset, int maxQuantity) where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(dataset);
        var byteCount = (long)dataset.Length * Unsafe.SizeOf<T>();
        if (byteCount < sizeof(ushort) || byteCount % sizeof(ushort) != 0 ||
            byteCount > maxQuantity * sizeof(ushort))
        {
            throw new ArgumentOutOfRangeException(nameof(dataset),
                $"The write data must occupy 1 to {maxQuantity} whole Modbus registers.");
        }

        return (int)(byteCount / sizeof(ushort));
    }

    private static int GetRegisterWriteElementSize<T>() where T : unmanaged
    {
        var elementSize = Unsafe.SizeOf<T>();
        ValidateRegisterElementLayout<T>(elementSize);
        return elementSize;
    }

    private static void ValidateRegisterElementLayout<T>(int elementSize) where T : unmanaged
    {
        // Common widths use matching integer types for FluentModbus's sizing and byte order conversion.
        if (elementSize is not (1 or 2 or 4 or 8) && Marshal.SizeOf<T>() != elementSize)
        {
            throw new NotSupportedException($"The memory size of {typeof(T)} differs from the size used for Modbus byte order conversion.");
        }
    }

    private static void ValidateAddressRange(int startingAddress, int quantity,
        [CallerArgumentExpression(nameof(startingAddress))] string? parameterName = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startingAddress, parameterName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(startingAddress, ushort.MaxValue - quantity + 1, parameterName);
    }

    private static void ValidateRegisterValueCount(int actualCount, int expectedCount)
    {
        if (actualCount != expectedCount)
        {
            throw new InvalidDataException($"The Modbus response contained {actualCount} register values. Expected {expectedCount}.");
        }
    }

    private static void ValidateResponseByteCount(int actualLength, int expectedLength)
    {
        if (actualLength != expectedLength)
        {
            throw new InvalidDataException($"The Modbus response contained {actualLength} data bytes. Expected {expectedLength}.");
        }
    }
}
