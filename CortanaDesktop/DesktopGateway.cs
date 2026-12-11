using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class DesktopGateway
{
	public static IPAddress? Find()
	{
		try
		{
			if (OperatingSystem.IsLinux())
				return LinuxDefaultGateway.Read();

			return NetworkInterface.GetAllNetworkInterfaces()
				.Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
				.SelectMany(adapter => adapter.GetIPProperties().GatewayAddresses)
				.Select(gateway => gateway.Address)
				.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any));
		}
		catch (Exception ex) when (ex is IOException or NetworkInformationException)
		{
			Log.Write("Agent", $"Could not read the IPv4 gateway: {ex.Message}");
			return null;
		}
	}

}
