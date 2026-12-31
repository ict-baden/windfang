// SPDX-License-Identifier: MIT
using System.Net;

namespace Windfang.Core.Security;

/// <summary>Adressen und Netze in der Schreibweise <c>10.0.0.5</c> oder <c>10.0.0.0/8</c>.</summary>
public static class Networks
{
    /// <summary>Ist eine Adresse oder ein Netz.</summary>
    public static bool IsValid(string? text) => TryParse(text, out _);

    /// <summary>Die Adresse liegt in einem der Netze; eine leere Liste lässt alles zu, eine unbekannte Adresse passt zu keinem.</summary>
    public static bool Allows(IReadOnlyCollection<string> networks, string? address)
    {
        if (networks.Count == 0) return true;
        if (!IPAddress.TryParse(address, out var ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return networks.Any(n => TryParse(n, out var network) && network.Contains(ip));
    }

    /// <summary>
    /// Schlüssel zum Zählen je Rechner: die Adresse, bei IPv6 das /64-Netz. Ein einzelner Anschluss bekommt dort 2^64 Adressen und könnte
    /// sonst für jeden Versuch eine andere nehmen.
    /// </summary>
    public static string CountingKey(string? address)
    {
        if (!IPAddress.TryParse(address, out var ip)) return "";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return ip.ToString();
        var bytes = ip.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return $"{new IPAddress(bytes)}/64";
    }

    /// <summary>Liest eine Adresse oder ein Netz; Rechneranteile in einem Netz werden übergangen.</summary>
    public static bool TryParse(string? text, out IPNetwork network)
    {
        network = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var ip)) return false;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && parts[0].Count(c => c == '.') != 3) return false; // „10“ gälte sonst als 0.0.0.10
        var bits = ip.GetAddressBytes().Length * 8;
        var length = bits;
        if (parts.Length == 2 && (!int.TryParse(parts[1], System.Globalization.NumberStyles.None, null, out length) || length > bits)) return false;
        var bytes = ip.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var keep = Math.Clamp(length - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - keep));
        }
        network = new IPNetwork(new IPAddress(bytes), length);
        return true;
    }
}
