using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace RemoteDesk
{
    internal static class NetworkInfo
    {
        public static string Summary()
        {
            var lines = new List<string>();
            try
            {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up ||
                        adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;
                    foreach (UnicastIPAddressInformation unicast in adapter.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                            continue;
                        string address = unicast.Address.ToString();
                        string kind = address.StartsWith("100.", StringComparison.Ordinal) ? "Tailscale" : "局域网";
                        lines.Add(kind + " · " + adapter.Name + "  " + address);
                    }
                }
            }
            catch (NetworkInformationException)
            {
                return "网络信息读取失败。";
            }

            if (lines.Count == 0)
                return "未检测到可用 IPv4 地址。";
            lines.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join(Environment.NewLine, lines);
        }
    }
}
