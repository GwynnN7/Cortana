using System.Globalization;
using System.Net;

namespace CortanaLib.Runtime;

public static class LinuxDefaultGateway
{
	private const uint RouteUp = 0x1;
	private const uint RouteGateway = 0x2;
	private const uint RouteReject = 0x200;

	public static IPAddress? Read() => Select(File.ReadLines("/proc/net/route"));

	internal static IPAddress? Select(IEnumerable<string> routes)
	{
		uint bestGateway = 0;
		uint bestMetric = uint.MaxValue;
		foreach (string route in routes)
		{
			string[] fields = route.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
			if (fields.Length < 8 || fields[1] != "00000000" || fields[7] != "00000000"
				|| !uint.TryParse(fields[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint flags)
				|| (flags & (RouteUp | RouteGateway | RouteReject)) != (RouteUp | RouteGateway)
				|| !uint.TryParse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint gateway) || gateway == 0
				|| !uint.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out uint metric)
				|| (bestGateway != 0 && metric >= bestMetric)) continue;

			bestGateway = gateway;
			bestMetric = metric;
		}

		// Linux prints the gateway as a native-endian integer containing the address bytes.
		return bestGateway == 0 ? null : new IPAddress(BitConverter.GetBytes(bestGateway));
	}
}
