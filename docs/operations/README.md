# Operations

How to install, configure, upgrade and monitor the Z-Wave integration.

## Requirements

- A Reeve host that provides SDK 1.16.0 or a later 1.x. The plugin's floor is the `minSdkVersion` in `reeve-plugin.json`. The plugin needs the
  permissions `workloads.deploy` and `workloads.command`, both required.
- A Z-Wave USB controller that zwave-js supports, attached to a `linux/amd64` or `linux/arm64` node, and visible there
  as a serial device. Prefer a stable `/dev/serial/by-id/...` path over `/dev/ttyUSB0`. Reeve accepts only a path under
  `/dev`, so a controller reached over the network (`tcp://...`) cannot be used. The controller's firmware is not part
  of the image.
- A workload provider (Kubernetes, Docker or Manual) that can pass a host serial device through, run the container as
  root and pin the workload to that node.
- Nodes that can pull `ghcr.io/reeve-iot/reeve-plugin-z-wave/zwave-adapter`. To pull through a mirror, copy the whole
  multi-platform image index with its digest unchanged (for example `oras cp`, `crane copy` or `skopeo copy --all`;
  copying one platform changes the digest) and add the registry to Reeve's `Mirrors` setting (see
  [selection](https://github.com/reeve-iot/reeve/blob/main/docs/operations/workloads-configuration.md#selection) in the
  Reeve documentation).
- Network access from the adapter to the backend's workload gateway (`wss://`, or `ws://` for a local setup). The
  adapter needs no other egress, and no broker or database.
- Optional: the four Z-Wave network keys, for secure (S0 and S2) inclusion.

Run one adapter per controller, on the node that holds it. Two adapters on one controller would fight over the serial
device.

## Installation

Install the plugin from its OCI artefact, `ghcr.io/reeve-iot/reeve-plugin-z-wave`, from the marketplace or as your own
OCI repository. The `deployment` section of `reeve-plugin.json` declares the `zwave-adapter` workload, and Reeve deploys
and reconciles it, issuing the adapter's gateway credentials per instance.

| Property | Value |
|---|---|
| Workload | `zwave-adapter`, kind `single-node`, image platforms `linux/amd64` and `linux/arm64` |
| Privileges | `runAsRoot: true`, and the serial device named by the `serialPort` parameter |
| Resources | requests 50m CPU and 128Mi memory, memory limit 256Mi |
| Volume | `cache`, 512Mi, mounted at `/var/lib/zwave-js`, criticality `recoverable` |
| Health | `adapter-session`, heartbeat every 30 s |
| Host requirement | `udev-serial`: the controller at a stable `/dev/serial/by-id` path |

On Kubernetes, label the node that holds the controller before you install, so the workload lands there. The
`nodeSelector` parameter defaults to this label:

```bash
kubectl label node <node> reeve-iot.dev/has-zwave-radio=true
```

Without a matching selector, the adapter can be scheduled onto a node that has no serial device, where it cannot start
`zwave-js-server`. See
[node preparation](https://github.com/reeve-iot/reeve/blob/main/docs/operations/deployment.md#node-preparation) in the
Reeve documentation for the other node labels and the pod-security requirements of a privileged adapter. Under the
Manual workload provider, Reeve renders the adapter's deployment for you to apply yourself; see
[workload configuration](https://github.com/reeve-iot/reeve/blob/main/docs/operations/workloads-configuration.md).

### Parameters

Set these when you install or edit the plugin instance. The manifest passes each one to the adapter as an environment
variable, except `nodeSelector`, which only places the workload.

| Parameter | Environment variable | Required | Default | Effect |
|---|---|---|---|---|
| `nodeSelector` | none | no | `reeve-iot.dev/has-zwave-radio=true` | Pins the adapter to the node that holds the controller, as `key=value`, for example `kubernetes.io/hostname=worker02`. |
| `serialPort` | `ZWave__SerialPort` | yes | none | Path to the controller under `/dev`, mounted into the container. Reeve can discover the device paths on the node, or you can enter one. |
| `s0Legacy` | `ZWave__NetworkKeyS0` | no | none | The S0 network key. |
| `s2Unauthenticated` | `ZWave__NetworkKeyS2Unauthenticated` | no | none | The S2 Unauthenticated key. |
| `s2Authenticated` | `ZWave__NetworkKeyS2Authenticated` | no | none | The S2 Authenticated key. |
| `s2AccessControl` | `ZWave__NetworkKeyS2AccessControl` | no | none | The S2 Access Control key. |

Reeve also sets `REEVE_GATEWAY_URL`, `REEVE_WORKLOAD_TOKEN`, `REEVE_INSTANCE_ID` and `REEVE_SPEC_HASH`. The four key
parameters are passwords, so Reeve stores them protected and accepts a secret provider reference in their place; see
[workloads](https://github.com/reeve-iot/reeve/blob/main/docs/reference/workloads.md).

### Plugin instance

| Field | Required | Default | Effect |
|---|---|---|---|
| Device id prefix (`AdapterInstanceId`) | yes | `default` | Prefix of this network's device ids, `<prefix>:<node id>`. It does not have to match anything on the adapter, and it must not contain a colon. Changing it gives every device a new id, so leave it alone once devices exist. |

## Configuration reference

### Adapter settings

The adapter reads the `ZWave` configuration section, in environment form `ZWave__<Name>`, with `__` for nesting. In a
managed deployment only the variables above are set; the rest keep their defaults.

| Setting | Default | Description |
|---|---|---|
| `AdapterInstanceId` | `default` | Instance id the adapter claims when `REEVE_INSTANCE_ID` is not set. Reeve always sets `REEVE_INSTANCE_ID`, and the gateway accepts only the id it assigned, so a managed deployment never uses this setting. |
| `SerialPort` | `/dev/ttyUSB0` | Controller path. |
| `ZwaveJsServerEntryPoint` | `/opt/zwave-js-server/bin/server.js` | The `zwave-js-server` CLI inside the image. |
| `ZwaveJsServerPort` | `3000` | Port of the embedded `zwave-js-server`. It listens on the container's loopback interface only and does not advertise itself over mDNS, so nothing outside the container can reach its unauthenticated API. |
| `CacheDirectory` | `/var/lib/zwave-js` | Working directory of `zwave-js-server`: the zwave-js network cache and the key-free server config file. It must be persistent. |
| `KeyHashStateFile` | `/var/lib/zwave-js/.key-hash` | One-way hash of the network keys, for change detection. |
| `NetworkKeyS0`, `NetworkKeyS2Unauthenticated`, `NetworkKeyS2Authenticated`, `NetworkKeyS2AccessControl` | unset | 32-hexadecimal-character keys. Either none is set, or all four are valid and different. |
| `StatePublishInterval` | `00:00:30` | How often the connected adapter re-checks the health of `zwave-js-server` and reports a change. A lost connection is reported at once. Values are never re-sent on a timer: each change is sent once, and the snapshot on every session reconnect re-establishes the current state. |
| `AppVersion` | `0.0.0-dev` | Application version echoed in HELLO. The image sets `REEVE_APP_VERSION` to its release version, and `REEVE_APP_VERSION` takes precedence over this setting. |
| `Supervisor__BackoffInitialSeconds`, `Supervisor__BackoffMaxSeconds` | `1`, `30` | Restart backoff of the `zwave-js-server` subprocess. |
| `Supervisor__CrashLoopWindowSeconds`, `Supervisor__CrashLoopMaxCrashes` | `60`, `3` | Crashes inside the window before the adapter reports a crash loop. It clears once the crashes are older than the window. |
| `Supervisor__SubprocessReadyTimeoutSeconds` | `30` | Time allowed for the subprocess to start listening. |

### Session variables

| Variable | Effect |
|---|---|
| `REEVE_GATEWAY_URL` | Gateway URL, `wss://<backend-host>/ws/workloads/<instance id>`. The adapter refuses to start when it is missing or not a `ws://` or `wss://` URL. |
| `REEVE_WORKLOAD_TOKEN` | Per-instance bearer token, sent as a header only. It is read again on every connect, so a reconnect picks up a rotated token. |
| `REEVE_SPEC_HASH` | Spec hash echoed in HELLO. |
| `REEVE_INSTANCE_ID` | Instance id claimed in HELLO. |
| `REEVE_APP_VERSION`, `REEVE_API_SCHEMA` | Optional application version and API schema tag echoed in HELLO. |

Reeve injects these for a managed deployment. The token and the network keys are the adapter's only secrets.

## Network keys

Z-Wave Security 2 needs four independent 16-byte keys, which you supply: S0, S2 Unauthenticated, S2 Authenticated and
S2 Access Control. Generate each with `openssl rand -hex 16`. Each value must be exactly 32 hexadecimal characters.

Leave all four empty, or enter all four. When one is missing, is not 32 hexadecimal characters or repeats another, the
adapter does not start `zwave-js-server`: a network that has secure devices must not run without its keys. The plugin
instance is then `Unhealthy` and its health names the field. Correct the parameter and Reeve redeploys the adapter.

Without keys the adapter logs `s2_inclusion_disabled` and refuses every inclusion strategy except `Insecure`, before any call reaches the controller.
Each refusal counts in `reeve_zwave_s2_disabled_rejections_total`. Use insecure inclusion for testing or for devices
with no secure support.

With the keys configured, the adapter writes `zwave-js-server.config.cjs` into the cache directory and starts
`zwave-js-server` with `--config` pointing at it. The file holds no key: it reads the four keys from the subprocess
environment. Without keys no config file is passed, because `zwave-js-server` refuses a config file that has no S0 key.

The adapter never generates, logs or sends the keys. Reeve stores them as protected password parameters; do not commit
them anywhere.

### Changing the keys

Keys cannot be changed in place: changing them means including every securely paired node again. The adapter keeps a
one-way hash of the four keys in `KeyHashStateFile`, never the keys, and logs `keys_changed_requires_reinclude` at start
when the configured keys differ from the hash. If the cache volume is lost, so is the hash, and the warning does not
appear.

## Pairing

1. Run the **Add a Z-Wave device** action on the plugin instance. Choose **Secure** or **Insecure**. Secure needs all
   four network keys; the device gets S2 when it supports it and S0 only when it needs it.
2. While the action waits for the device, put the device into inclusion mode as its manual describes, usually with a
   button. Inclusion stays open while the action waits. It ends on the controller when the action is cancelled or
   fails, when the adapter stops, and after 30 seconds without a sign of the action, for example because the browser was
   closed or the phone was locked.
3. A secure device asks for security classes. The action lists the classes it requests; clear any you do not want to
   grant. Refusing all of them includes the device without security.
4. For S2 Authenticated or S2 Access Control the action shows the end of the device's key (DSK) and asks for its first
   five digits, the PIN printed on the device or its QR label. Check that the shown part matches the label before you
   enter the PIN.
5. The action finishes with the new node id, and warns when the node joined with lower security than intended, for
   example after a mistyped PIN. Cancelling at the grant or PIN step aborts the secure bootstrap, and the device joins
   without security. Reeve cannot exclude a device, so to retry, remove the device from the network with another Z-Wave
   tool that can use the controller while the adapter is stopped, then run the action again. The device appears in Reeve
   once its interview finishes, which can take minutes for a battery device that sleeps.

Only one inclusion runs at a time. Starting a second one while the first is open is refused,
and so is starting one while the adapter reconnects to zwave-js. When the controller never answers the start, the action
gives up after 20 seconds, and the adapter can take 40 seconds until it accepts the next one.

**Add a Z-Wave device** is the plugin's only instance action. Reeve has no action to exclude a device, rebuild routes
or remove a failed node; use another Z-Wave tool for those. When a node leaves the network, its device is marked
unavailable and is not deleted; remove the device in Reeve.

## Commands and availability

A command succeeds only when zwave-js reports that the device took it. Reeve shows it as failed, with the reason, when
the device refuses it or does not acknowledge it or when the controller is not available, and as timed out when no
answer comes within 15 seconds. A sleeping device can still take a timed-out command when it wakes up. The host carries
the command to whichever backend replica holds the adapter's session.

Without Supervision a device only acknowledges that it received a command, and a device that answers "working" (a slow
lock, for example) can still fail later. In both cases its next state report shows the outcome.
A command that times out, or whose connection is lost before the answer, may have been carried out too, and its error
says so.

A node that zwave-js marks as dead is unavailable in Reeve until it answers again. It stays the device it was, also when
the adapter restarts meanwhile. The adapter then logs a warning that names the node, because it cannot describe the node
until it answers. When the controller is lost, every device becomes unavailable until the adapter has it back. zwave-js
itself needs about 10 seconds to give up on a lost controller, and about 10 more until the health names the cause. A
battery device that sleeps stays available.

## Stopping the adapter

The adapter normally stops within a few seconds: it ends an open inclusion and lets zwave-js write its cache. When
zwave-js no longer responds, that takes up to 5 seconds for the inclusion and 3 more before zwave-js is killed. Give the
container a grace period of at least 10 seconds, the default of `docker stop`. If the container is killed earlier, an
interview that has just finished can be lost, and the controller can stay in inclusion.

## Cache volume

The `cache` volume holds the zwave-js network cache, the key hash and the key-free server config. The Z-Wave network
itself, with its node table and keys, lives inside the controller, and the adapter does not back it up.

If the volume is lost, nothing is orphaned, but zwave-js interviews every node again, which can take a long time on a
battery-powered network, and the key-change warning does not fire. Keep the volume with the rest of your stateful
storage. A topology-bound storage class keeps the volume on the node it first landed on,
which suits a controller that cannot move.

## Upgrading

Install the new plugin version. Reeve replaces the plugin and redeploys the adapter at the image digest stamped into
that release. The plugin and the adapter always come from the same `vX.Y.Z` release. The cache volume carries over.

Install a version whose `minSdkVersion` your Reeve satisfies. Changing the network keys is not an upgrade step, it
means including every secure node again (see [Changing the keys](#changing-the-keys)).

## Health and metrics

The adapter's health frame is `Online` while the `zwave-js-server` subprocess is healthy, its WebSocket is connected and
the node inventory has been replayed. Otherwise it is `Degraded`, with the last error. The frame's metadata also carries
`networkKeysConfigured`, `zwaveJsServerProcessRunning`, `webSocketConnected`, `subprocessCrashLooping` and
`reconnectAttempts`, which counts starts of the `zwave-js-server` subprocess. Reeve's `adapter-session` health mode
follows the session, and a plugin whose adapter session has been absent for 180 seconds has its devices marked offline.

Inside the container, `GET /healthz` and `GET /readyz` on port 8081 return 200 `{"status":"ok"}` while the subprocess is
healthy and its WebSocket is connected, and 503 otherwise.

The plugin's health follows the controller. Its diagnostics report `adapterOnline`, `controllerReady`, `adapterInstanceId`,
`knownNodeCount`, `undescribedDeadNodeCount` and `commandFacadeGranted`. `undescribedDeadNodeCount` counts the dead nodes
that the adapter could not describe since the plugin started; the adapter log names them.

| Health | Meaning |
|---|---|
| `Healthy` | The adapter is connected to the controller. |
| `Unhealthy` | The controller is not available. The message carries the cause, for example the serial port error of zwave-js or the refused network key. |
| `Degraded` | The plugin was not granted `workloads.command`, so it cannot command the adapter. |
| `Unknown` | The adapter has not reported its controller yet, has no session with Reeve, or has its session on another backend replica. The message says which. The plugin checks the session every 10 seconds. |

The adapter records these counters on the .NET meter `Reeve.Adapters.ZWave`. It ships no exporter, so a collector in
the process has to read them.

| Metric | Counts |
|---|---|
| `reeve_zwave_reconnect_attempts_total` | WebSocket connections established to `zwave-js-server`, the first included. |
| `reeve_zwave_subprocess_restarts_total` | Starts of the `zwave-js-server` subprocess, the first included. |
| `reeve_zwave_commands_sent_total` | WebSocket commands sent to `zwave-js-server`. |
| `reeve_zwave_value_updates_published_total` | Node value updates published to Reeve. |
| `reeve_zwave_inclusion_events_published_total` | Nodes added by an inclusion and published to Reeve. |
| `reeve_zwave_s2_disabled_rejections_total` | Secure inclusion requests refused because the network keys are not configured. |

`zwave-js-server` writes its output to the adapter's log, prefixed `zwave-js-server:`. Read it with `kubectl logs` or
`docker logs`.

## Troubleshooting

See the [FAQ](../faq.md) for symptoms and fixes: a server that does not start, a controller that is not detected, an
adapter on the wrong node, refused secure inclusion, devices that do not appear and switches without channels.
