# Reeve Z-Wave

Z-Wave integration for [Reeve](https://github.com/reeve-iot/reeve). It pairs and controls Z-Wave devices through a
USB Z-Wave controller, using zwave-js to speak the protocol.

The integration has two parts that are released together:

| Part | What it is |
|---|---|
| Plugin (`src/Reeve.Plugins.ZWave`) | An in-process plugin that the Reeve backend loads. It turns Z-Wave nodes into Reeve devices, parses their state, sends commands and runs the **Add a Z-Wave device** action. A release publishes it as an OCI artifact, `ghcr.io/reeve-iot/reeve-plugin-z-wave`. |
| Adapter (`src/Reeve.Adapters.ZWave`) | A container that runs on the node holding the controller. It supervises a bundled `zwave-js-server`, owns the serial port and talks to the backend over the workload gateway. A release publishes it as the image `ghcr.io/reeve-iot/reeve-plugin-z-wave/zwave-adapter`. |

Reeve deploys the adapter itself, from the `zwave-adapter` workload that the plugin's manifest declares.

## Requirements

- A Reeve host that provides SDK 1.16.0 or a later 1.x, with a workload provider (Kubernetes, Docker or Manual) for the
  adapter.
- A Z-Wave USB controller that zwave-js supports, attached to a `linux/amd64` or `linux/arm64` node. Use a stable
  `/dev/serial/by-id/...` path for it. Reeve accepts only a path under `/dev`, so a controller reached over the network
  (`tcp://...`) cannot be used.
- The adapter runs as root, because it opens the serial device. The plugin manifest declares this and Reeve asks for
  consent at install.
- Optional: the four Z-Wave network keys, which secure (S0 and S2) inclusion needs.

## Installation

Install the **Z-Wave (zwave-js)** plugin from the Reeve plugin marketplace, or add the OCI repository
`ghcr.io/reeve-iot/reeve-plugin-z-wave` yourself. Reeve then deploys the adapter from the image digest stamped into
the plugin release.

On Kubernetes, label the node that holds the controller. The plugin's `nodeSelector` parameter defaults to this label:

```bash
kubectl label node <node> reeve-iot.dev/has-zwave-radio=true
```

## Configuration

Set these parameters when you install or edit the plugin instance:

| Parameter | Required | Effect |
|---|---|---|
| `serialPort` | yes | Path to the controller under `/dev`, for example `/dev/serial/by-id/usb-Zooz_800...`. |
| `nodeSelector` | no | Node that holds the controller, as `key=value`. Defaults to `reeve-iot.dev/has-zwave-radio=true`. |
| `s0Legacy`, `s2Unauthenticated`, `s2Authenticated`, `s2AccessControl` | no | The four network keys, each 32 hexadecimal characters and all different. Enter all four or none; secure inclusion needs them. |

Then run the **Add a Z-Wave device** action on the plugin instance and put the device into inclusion mode. The
[operations guide](docs/operations/README.md) covers keys, pairing, upgrades and troubleshooting.

## Supported devices

The plugin maps these Z-Wave command classes: Binary Switch, Multilevel Switch, Color Switch, Binary Sensor,
Multilevel Sensor, Meter, Notification, Battery, Door Lock, Thermostat Mode, Thermostat Setpoint and Central Scene.
Switches (including multi-endpoint switches as channels), door locks and thermostats can be controlled. Sensors,
detectors, meters and scene controllers are read-only. Dimmers and lights are discovered but cannot be controlled.

Window coverings are not supported. A cover that uses the Window Covering command class appears as an unknown device,
and a motor or shade that uses Multilevel Switch appears as a light. Neither can be controlled.

Reeve cannot exclude a device. A device excluded with another Z-Wave tool becomes unavailable in Reeve and stays listed
until you remove it there.

The [architecture overview](docs/architecture/README.md#device-mapping-rules) lists every rule.

## Documentation

- [Operations](docs/operations/README.md): requirements, installation, configuration, network keys, pairing,
  upgrades, health and metrics.
- [Architecture](docs/architecture/README.md): how the plugin and the adapter work together, and the device mapping
  rules.
- [FAQ](docs/faq.md): known problems and their fixes.
- [Contributing](CONTRIBUTING.md): building, testing and releasing.
- [Security](SECURITY.md): reporting a vulnerability and how network keys are handled.

## Licence

MIT, see [LICENSE](LICENSE). The third-party works the release artefacts carry are described in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
