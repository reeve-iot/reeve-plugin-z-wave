# Changelog

All notable changes to this project are recorded here, following
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The plugin and the adapter image are released together
under one `vX.Y.Z` tag.

## [1.0.0] - 2026-12-27

First release, built against the Reeve 1.16.0 SDK. It needs a Reeve host that provides SDK 1.16.0 or a later 1.x, and
its release is signed with the Reeve publisher's ML-DSA-65 key.

### Added

- The Z-Wave plugin (`ghcr.io/reeve-iot/reeve-plugin-z-wave`) and its adapter image
  (`ghcr.io/reeve-iot/reeve-plugin-z-wave/zwave-adapter`, for `linux/amd64` and `linux/arm64`), which Reeve deploys
  from the plugin's `zwave-adapter` workload onto the node that holds the Z-Wave USB controller.
- Devices from these command classes: Binary Switch, Multilevel Switch, Color Switch, Binary Sensor, Multilevel Sensor,
  Meter, Notification, Battery, Door Lock, Thermostat Mode, Thermostat Setpoint and Central Scene. A node becomes a
  light, lock, thermostat, switch, smoke and CO detector, gas detector, sensor or scene controller, or an unknown
  device whose values stay raw.
- Control of switches, door locks and thermostats. A switch with several Binary Switch endpoints appears as one
  channel per endpoint. Thermostat temperatures convert between Celsius and Fahrenheit, and setpoints are typed
  (heating and cooling). A command that the device refuses or does not answer, or that finds no controller, fails with
  the reason, and so does a command for a device the plugin cannot control.
- Availability: a node that zwave-js marks as dead is unavailable, and a lost controller makes every device unavailable
  and the plugin unhealthy, with the cause in its health. A dead node stays the device it was when the
  adapter restarts.
- Sensor readings for temperature, humidity, illuminance, CO2, particulate matter, formaldehyde, soil moisture,
  noise, UV, power, energy, voltage, current, contact, motion, occupancy, leak, vibration and tamper, with accumulated
  energy converted to watt-hours, and a low battery warning. Produced energy and power stay apart from consumed, and
  each endpoint of a node keeps its own reading, both as unmapped properties. A reading in a unit Reeve does not use, such as VOC in ppm, keeps its own unit as an
  unmapped property.
- Central Scene button presses as device events: single, double and triple click, hold and release.
- The **Add a Z-Wave device** instance action, with secure (S2, or S0 for devices that need it) and insecure
  inclusion, a security class grant step, a PIN step for the device key, and a refusal of secure inclusion without
  network keys. An inclusion ends on the controller when the action ends, when the adapter stops, and after 30 seconds
  without a sign of the action.
- Network key handling by environment variable only, with a one-way hash that flags changed keys at start-up. An
  incomplete, malformed or repeated key is refused by name before zwave-js starts.
- Redescribe with an interview refresh for a node.
- A supervised `zwave-js-server` with restart backoff and crash-loop reporting, a health endpoint on port 8081, and
  the `reeve_zwave_*` metric instruments.
- A cache volume (`/var/lib/zwave-js`) for the zwave-js network cache.
- Third-party notices for the NuGet, npm, Node.js and Alpine packages in the adapter image.

### Security

- Door lock user codes, admin codes and User Credential values (command classes 0x63 and 0x83, and any value
  zwave-js marks secret) no longer leave the adapter. Before, every reported or interviewed code was published to
  Reeve as raw device state and republished on each reconnect. The plugin also drops these values if an older adapter
  sends them.
- `zwave-js-server` no longer inherits the workload token or the adapter's own network key variables from the
  adapter's environment, so its logs and crash reports cannot pick them up. It still gets the keys, under its own
  variable names, when all four are configured. It runs as the same user as the adapter, so this is not isolation.
- The adapter image's npm bundle moves `cross-spawn`, `minimatch` and `moment` to fixed releases
  (GHSA-ghv9-86vm-4v8m, GHSA-g3hv-75wg-m249, GHSA-4p3w-j4w9-5jqw), and `ws` past GHSA-37g9-w4hg-h9qr.
- The adapter image's base images and its Dockerfile frontend are pinned by digest and the workflows' actions by commit, and Renovate keeps both
  pins current.

[1.0.0]: https://github.com/reeve-iot/reeve-plugin-z-wave/releases/tag/v1.0.0
