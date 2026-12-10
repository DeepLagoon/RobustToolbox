# Per-IP limits for game relays

A UDP relay combines many players behind one source IP. The server can apply
separate connection limits to a configured list of exact relay IP addresses.
An empty list is the default and preserves the ordinary per-IP rules.

Example server configuration:

```toml
[net]
relay_addresses = "194.247.186.245"
relay_max_ip_connections = 100
relay_max_rapid_connections = 200
relay_rapid_connection_decay = 100
relay_rapid_connection_window = 60.0
```

`relay_addresses` accepts comma-separated IPv4 and IPv6 literals. IPv4-mapped
IPv6 addresses match their IPv4 equivalent. Hostnames, CIDR ranges, endpoints
with ports, IPv6 scope identifiers and abbreviated IPv4 forms are rejected.
Every listed address gets its own counters, rather than sharing a single quota
with all other relays.

The ordinary `max_ip_connections`, `max_rapid_connections`,
`rapid_connection_decay` and `rapid_connection_window` settings continue to
apply to all other addresses. Their configured values are not changed by
enabling relay limits. In particular, adding a relay does not automatically
undo any previous global increases made by the administrator.

All five relay settings are server-only, archived CVars and support changes
while the server is running. For example, from an in-game F3 console with
server-command rights:

```text
> cvar net.relay_addresses "194.247.186.245"
> cvar net.relay_max_ip_connections 100
> cvar net.relay_max_rapid_connections 200
> cvar net.relay_rapid_connection_decay 100
> cvar net.relay_rapid_connection_window 60
```

The `>` prefix forwards F3 commands to the server. In the actual server console,
omit that prefix. Persist the desired settings in the server configuration for
the next startup. The feature first requires deploying an engine containing
this code; these commands cannot add the feature to an older running process.

An update is published to the network thread as one immutable policy snapshot.
Invalid input logs an error and leaves the last valid policy active; at initial
startup the fallback is ordinary limits. Correct the invalid CVar value before
making further changes: querying a CVar shows its stored value, which may have
been rejected by the policy validator.

Adding or removing an IP resets only that IP's accumulated rapid-attempt debt.
It does not erase its count of existing connections. Numeric limit updates keep
the debt and do not postpone an already scheduled decay unless the decay
interval itself changes. Removing a relay, or lowering its concurrent cap,
does not kick existing clients; the new cap governs subsequent handshakes.

Relays still obey the total `net.max_connections` cap, connection approval,
authentication, bans and all other server admission rules. Excessive relay
attempts still accumulate debt and eventually use the ordinary silent-drop
behavior. These settings address connection admission only; they do not repair
UDP packet loss between a relay and the server or restore original player IPs.

A listed source IP is not an authenticated identity: UDP source addresses can
be spoofed. Never use relay membership to skip the existing handshake or account
checks, to grant privileges, or to exempt accounts from bans. Keep the relay's
concurrent and attempt limits finite and within the server's intended capacity.
