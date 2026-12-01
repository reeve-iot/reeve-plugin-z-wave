# Security policy

## Reporting a vulnerability

Report privately through GitHub private vulnerability reporting: use **Report a vulnerability** on this
repository's **Security** tab, or open
[a new advisory](https://github.com/reeve-iot/reeve-plugin-z-wave/security/advisories/new). Do not open a public
issue or pull request for a vulnerability.

Include the affected version, how to reproduce the problem, and what an attacker gains. We discuss the fix in the
advisory and publish it once a fixed release is out.

A vulnerability in Reeve itself belongs to [`reeve-iot/reeve`](https://github.com/reeve-iot/reeve/security).

## Supported versions

Security fixes go into the newest release. Upgrade to it before reporting a problem found on an older one.

## What the integration trusts

- The plugin runs inside the Reeve backend with the trust of any native plugin.
- The adapter runs as root, because it opens the Z-Wave controller's serial device. Run it only on nodes where that is
  acceptable.
- The adapter talks to the backend over an outbound workload session, authenticated with a per-instance bearer token
  that Reeve issues. The token is sent as a header only and read again on every connect.
- The bundled `zwave-js-server` listens on the container's loopback interface only and does not advertise itself over
  mDNS. Its API has no authentication, so nothing outside the adapter's container can reach it.

## Network keys

Secure inclusion uses four 16-byte network keys that you supply. They are passed to the adapter as environment
variables, and the adapter hands them to `zwave-js-server` through its environment. The config file the adapter writes
for `zwave-js-server` holds no key. The adapter never generates, logs or sends a key in a payload, and the plugin
learns only whether the keys are configured. The adapter keeps a one-way hash of the keys, never the keys, to notice a
change.

A door lock's user codes, admin code and credentials (User Code and User Credential command classes) stay in the
adapter: it does not publish them to Reeve, so they never become device state.

Anyone who holds the keys and can hear your network can read the traffic of securely included devices. Store the keys
in Reeve's secret handling or a secret provider, and do not commit them. Changing a key orphans every securely
included node, which must then be included again.
