using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;

namespace SnowyRiver.Modbus.FluentModbus;

internal static class IpEndPointHelper
{
    public const int DefaultPort = 502;

    public static bool TryParseEndpoint(ReadOnlySpan<char> value, [NotNullWhen(true)] out IPEndPoint? result)
    {
        result = null;
        var addressLength = value.Length;
        var lastColonPos = value.LastIndexOf(':');

        // A port can follow a bracketed IPv6 address or an address with a single colon separator.
        if (lastColonPos > 0 && (value[lastColonPos - 1] == ']' || value.IndexOf(':') == lastColonPos))
        {
            addressLength = lastColonPos;
        }

        var port = (uint)DefaultPort;
        if (addressLength < value.Length &&
            (!uint.TryParse(value[(addressLength + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
             port > IPEndPoint.MaxPort))
        {
            return false;
        }

        if (!IPAddress.TryParse(value[..addressLength], out var address))
        {
            return false;
        }

        result = new IPEndPoint(address, (int)port);
        return true;
    }
}
