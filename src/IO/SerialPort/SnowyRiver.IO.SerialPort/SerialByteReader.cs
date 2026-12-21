namespace SnowyRiver.IO.SerialPort;

internal sealed class SerialByteReader(Func<CancellationToken, ValueTask<int>> waitForBytesAsync, Func<int> readByte)
{
    private int _availableBytes;

    public void ResetAvailableBytes() => _availableBytes = 0;

    public async ValueTask<int> ReadByteAsync(CancellationToken cancellationToken)
    {
        if (_availableBytes == 0)
        {
            _availableBytes = await waitForBytesAsync(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var value = readByte();
        _availableBytes--;
        return value;
    }
}
