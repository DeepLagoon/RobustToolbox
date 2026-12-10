using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Lidgren.Network;

namespace Robust.Shared.Network;

public sealed partial class NetManager
{
    private NetRelayConnectionLimits _relayConnectionLimits = NetRelayConnectionLimits.Empty;

    private void RelayConnectionLimitsChanged(string _) => UpdateRelayConnectionLimits();
    private void RelayConnectionLimitsChanged(int _) => UpdateRelayConnectionLimits();
    private void RelayConnectionLimitsChanged(double _) => UpdateRelayConnectionLimits();

    private void UpdateRelayConnectionLimits()
    {
        if (!TryGetRelayConnectionLimits(out var limits))
            return;

        foreach (var netPeer in _netPeers)
            netPeer.Peer.Configuration.RelayConnectionLimits = limits;
    }

    private bool TryGetRelayConnectionLimits(out NetRelayConnectionLimits limits)
    {
        if (TryParseRelayConnectionLimits(
                _config.GetCVar(CVars.NetRelayAddresses),
                _config.GetCVar(CVars.NetRelayMaxIpConnections),
                _config.GetCVar(CVars.NetRelayMaxRapidConnections),
                _config.GetCVar(CVars.NetRelayRapidConnectionDecay),
                _config.GetCVar(CVars.NetRelayRapidConnectionWindow),
                out var parsed, out var error))
        {
            limits = _relayConnectionLimits = parsed;
            return true;
        }

        limits = _relayConnectionLimits;
        _logger.Error($"Invalid relay connection limits: {error}. Keeping the previous policy (ordinary limits at startup).");
        return false;
    }

    internal static bool TryParseRelayConnectionLimits(string addresses, int maximumIpConnections,
        int maximumRapidConnections, int decay, double window, out NetRelayConnectionLimits limits, out string? error)
    {
        limits = NetRelayConnectionLimits.Empty;
        var parsed = new List<IPAddress>();
        foreach (var token in addresses.Split(',', StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrWhiteSpace(addresses))
                break;
            // Exact literal IPs only: no DNS lookups, CIDR ranges, endpoints or numeric IPv4 shorthand.
            if (token.IndexOfAny(['[', ']', '%', '/']) >= 0 || !IPAddress.TryParse(token, out var ip) ||
                ip.AddressFamily == AddressFamily.InterNetwork && token != ip.ToString())
            {
                error = $"net.relay_addresses contains an invalid exact IP address: '{token}'";
                return false;
            }
            parsed.Add(ip);
        }

        try
        {
            limits = new NetRelayConnectionLimits(parsed, maximumIpConnections, maximumRapidConnections, decay, window);
            error = null;
            return true;
        }
        catch (ArgumentOutOfRangeException e)
        {
            error = $"{e.ParamName} must be finite and greater than zero";
            return false;
        }
    }
}
