# Architecture

This repository connects a Z-Wave network to [Reeve](https://github.com/reeve-iot/reeve). It does not implement the
Z-Wave protocol (that is zwave-js), manage the controller's firmware or back up the controller's network.

## Building blocks

The integration is an external plugin of Reeve with a radio-pinned sidecar. Reeve's plugin host loads the plugin
in-process, and because the manifest declares a `single-node` workload, Reeve's workload provider also deploys the
adapter on the node that holds the controller. The two halves talk only through Reeve's workload gateway, over a
session the adapter opens. The split exists because the adapter has to run on the machine that physically holds the USB
controller.

```text
 Reeve backend (workload gateway) <-- in-process --> Reeve.Plugins.ZWave
        ^
        | workload session (WebSocket, bearer token)
        | discovery, state and health up; adapter commands down
 Reeve.Adapters.ZWave --> zwave-js-server (child process, WebSocket) --> USB controller
```

| Part | Path | Role |
|---|---|---|
| Contracts | `src/Reeve.Adapters.ZWave.Contracts` | Every Z-Wave wire type: envelopes, discovery metadata keys, command kinds and error codes. It has no package dependencies. |
| Plugin | `src/Reeve.Plugins.ZWave` | `ZWavePlugin` (discovery, device registry, commands, inclusion), `ZWaveCommandClassMapper` (classification), `ZWaveStateParser`, `ZWaveCommandTranslator`, `ZWaveTelemetryIngestor` and `ZWaveCanonicalMaps`. |
| Adapter | `src/Reeve.Adapters.ZWave` | `SessionBridge` (the workload session owner), `ZwaveJsServerSupervisor` and `ZwaveJsServerProcess` (the subprocess), `ZwaveJsWebSocketClient`, `HealthEndpointService` and `KeyHashRotationCheck`. |
| Manifest | `reeve-plugin.json` | The plugin identity, permissions and the `zwave-adapter` workload with its parameters, privileges and cache volume. It becomes the OCI artefact's config. |

The plugin and the adapter depend only on the published Reeve SDK packages. All communication with the backend goes
over the workload session, and the plugin keeps its state through the host's services.

## Runtime

### Adapter

The adapter starts the bundled `zwave-js-server` under Node as a supervised subprocess and talks to it over a local
WebSocket. The server runs with the cache directory as its working directory and receives the serial port,
`--port`, `--host 127.0.0.1` (loopback only) and `--disable-dns-sd` (no mDNS advertisement). With all four network keys
configured it also receives `--config` naming `zwave-js-server.config.cjs` in the cache directory. That file holds no
key; it reads the keys from the subprocess environment. The server's output goes to the adapter's log: stderr and
`[WARNING]` lines as warnings, `[ERROR]` lines as errors, the rest as information.

The supervisor restarts a server that exits, or that does not listen within the ready timeout, with exponential backoff
(1 s initial, 30 s maximum by default). The backoff resets only after a run that outlasted the crash-loop window. Three
crashes within 60 s report a crash loop: the adapter logs an error and reports `Degraded`, and the supervisor keeps
restarting. The crash loop clears by itself once the crashes are older than the window.

`/healthz` and `/readyz` on port 8081 answer 200 with `{"status":"ok"}` only while the supervisor is healthy and the
WebSocket is connected, and 503 otherwise.

The Reeve SDK's workload session client owns the HELLO, the snapshot on reconnect, heartbeats, acknowledgements,
de-duplication and reconnect backoff. The adapter implements the session owner. It reads the session credential again
on every connect and sends it as a bearer header only. It reports its health only when it changes, never on a timer:
`Online` while the subprocess is healthy, the WebSocket is connected and the node inventory has been replayed, otherwise
`Degraded` with the last error. The health metadata carries whether the network keys are configured, never the keys.

The last error is the error zwave-js threw, taken from the server's output, else the exit code. The host does not hand
health frames to the plugin, so the adapter also publishes the controller's status as a state frame, described under
[availability](#availability).

To stop the server, the supervisor sends SIGTERM and kills it only when it has not exited after 3 seconds. zwave-js
writes its cache with a delay, and a killed server would lose the interview it has just finished.

The supervisor does not start the server at all when the network keys are incomplete, malformed or repeated. The keys
are optional as a set, but a network that has secure nodes must never come up without them.

On connecting to zwave-js the adapter requests API schema 35 and calls `start_listening`, which returns the whole known
network. It replays that as discovery, so a restart does not leave Reeve with an empty snapshot until each node reports.
The answer is applied where messages are received, before the next message is read. A node becomes ready, with its
values, moments after the inventory was sent, and the older inventory must not replace that. The node read at the end of
a redescribe is applied the same way.
A failure after the connection is made, in that handshake or while handling a message, closes the socket and the adapter
reconnects and replays again. Node dumps follow the zwave-js server's node state: `productId` and `productType` travel
as `0x`-prefixed four-digit hex, the generic label of `deviceClass` becomes the device class, and the vendor is the
node's manufacturer once its interview has read it.

A node's values are known only once its interview has finished. The node `ready` event carries the full dump, and the
adapter describes the node again from it. The dump is cached at discovery and not refreshed by value updates, so the
latest reported value of each value id is overlaid on it.

State frames carry the full value coordinates: command class, endpoint, property and property key. Meter and
Thermostat Setpoint encode the property key numerically, so a value id accepts a JSON number, and a write sends a
numeric key back as a number. Central Scene value notifications, which carry button presses, travel as state frames but
are never cached in the snapshot, or they would repeat on every reconnect. Value notifications of other command classes
are dropped. Discovery frames and the snapshot carry only the command classes the plugin maps: Binary Switch (0x25),
Multilevel Switch (0x26), Binary Sensor (0x30), Multilevel Sensor (0x31), Meter (0x32), Color Switch (0x33), Thermostat
Mode (0x40), Thermostat Setpoint (0x43), Central Scene (0x5B), Door Lock (0x62), Notification (0x71) and Battery
(0x80). Live value updates of every other class still flow, except User Code (0x63), User Credential (0x83) and any
value zwave-js marks secret: a lock's codes and credentials never leave the adapter, and the plugin drops them too.

Each value frame carries the unit zwave-js reported last. A sensor can change its unit after the interview, and
zwave-js then sends `metadata updated` before the value; the adapter republishes the node's discovery, because a
setpoint command converts by the unit in it.

The controller itself is a node in zwave-js. The adapter leaves it out of discovery.

zwave-js reports a low battery as a notification without a value. The adapter turns it into the Battery value `isLow`.

The workload session has no node-removal frame. When a node is excluded, the adapter drops it from the snapshot and
sends one state frame whose telemetry is only `nodeRemoved: true`. The plugin forgets the node and marks its device
unavailable. The frame is not replayed, so an exclusion made while the adapter has no session leaves the device as it
was.

#### Availability

Two state frames carry availability instead of a value. `nodeReachable` follows the node status of zwave-js: false when
the node is dead, true when it is alive again. `controllerReady`, with `controllerError` as the cause, has the external
id `<instance>:controller`: false when the connection to zwave-js is lost or the server cannot start, true once the
node inventory has been replayed. Both are part of the snapshot, after the values, because a value marks a device
online. A starting adapter publishes no controller status until it knows one.

After a restart, zwave-js restores its nodes from the cache. A sleeping node is ready at once, with its cached values.
A mains-powered node has to answer first. Until it does, zwave-js lists it with `ready: false`, a complete interview and
no values. The adapter does not describe such a node: a description without values would turn the device into an unknown
one. It keeps the description it has, or Reeve keeps the device it stored, and only `nodeReachable: false` is sent once
zwave-js marks the node dead. The full description follows when the node answers, and a node that Reeve does not know
yet appears only then. The adapter logs a warning for each dead node it has not described. A node whose interview is
not complete is described at once and again when it is ready.

The plugin passes `nodeReachable` on as the device's availability. On `controllerReady: false` it marks every device it
knows unavailable and reports itself `Unhealthy` with the cause. An adapter that is gone publishes nothing, so the plugin
also reads the ownership of the session every 10 seconds. Without a session, or with one on another replica, its health
is `Unknown`: the host judges a lost session itself, and only the replica that holds it hears the controller.

The plugin refuses a command for a node that was not described since the plugin started. The error says whether the node
is dead, or that it is not ready or has left the network.

#### Inclusion

`begin_inclusion` maps the strategy names `Default`, `Insecure`, `SecurityS0` and `SecurityS2` to the zwave-js
strategies and refuses any other name with `invalid_strategy`. Every strategy but `Insecure` is refused with
`s2_inclusion_disabled` unless all four network keys are configured.

For `Default` and `SecurityS2`, zwave-js asks the requesting client to grant security classes and to enter the device
PIN. The adapter keeps one inclusion status (`idle`, `waiting_for_device`, `grant_security_classes`, `validate_dsk`,
`included`, `failed`), answers it to `inclusion_status`, and forwards `grant_security_classes` and
`validate_dsk_and_enter_pin` only while the controller waits for them (`inclusion_phase_mismatch` otherwise). An aborted
bootstrap returns to waiting, because zwave-js still adds the node, with low security. A dropped zwave-js session fails
a running inclusion, and the adapter ends it on the controller when it is connected again. It
accepts no `begin_inclusion` until then, or that clean-up would end the new inclusion.

One inclusion runs at a time, owned by the flow id that began it. `begin_inclusion` is refused with
`inclusion_already_running` while one is open. While an inclusion is open, a poll, grant, PIN or stop carrying another
flow's id is refused with `inclusion_phase_mismatch`; a request without a flow id, and a stop sent when no inclusion is
open, always applies.

An open inclusion lets any device join, and zwave-js never ends it by itself, so the adapter does. A 30-second lease
covers the wait for a device: every `inclusion_status` poll carrying the owner's id renews it, and when it runs out the
adapter stops the inclusion and reports `failed`. A stop the controller did not confirm is sent again after another 30
seconds, and until then a new inclusion is refused. The grant and PIN steps have no lease, because zwave-js limits them
itself. When the adapter stops, it ends an open inclusion first, within 5 seconds.

Because zwave-js ignores `stopInclusion` once it has found the node, a stop at the grant or PIN step first answers the
pending request with no granted classes or an invalid PIN, so zwave-js aborts the bootstrap at once and the node joins
without security.

The adapter sends zwave-js one begin or stop at a time and waits for its answer. A begin that overlaps a finishing stop
would never be answered, because zwave-js discards every inclusion task when the stop ends.

### Plugin

Discovery frames carry the vendor value-descriptor list as a JSON string in metadata. The plugin classifies the node
from the command classes and descriptors it exposes, and the same descriptors decide which state keys the parser reads.
Without the descriptors the device degrades to an unknown type and its state takes Reeve's raw path; the plugin logs
that once per instance, at debug level, and never drops the device. An empty list is not a degradation: it is a node
with no command class the plugin maps.

The `include-device` instance action (**Add a Z-Wave device**) runs inclusion as a flow. It sends `begin_inclusion`,
polls `inclusion_status` once a second, turns a grant request into a form of the requested security classes and a PIN
request into a PIN form, and sends the answers back. A flow the host ends, and a flow that fails after
`begin_inclusion`, sends `stop_inclusion` with its flow id and waits for the answer, so that the next flow finds the
controller free.

The plugin has no other instance action.

Device ids are `<prefix>:<node id>`, where the prefix is the plugin instance's `AdapterInstanceId` setting. The prefix
does not have to match anything on the adapter, and changing it gives every device a new id. The plugin refuses a prefix
that contains a colon. Commands and redescribe read the node id from the part after the colon.

Central Scene presses become stateless device events on any discovered device, so a dimmer or switch with scene buttons
reports its presses too. The scene number becomes the button index and the key attribute becomes the event type: key
pressed is a single click, pressed twice or three times a double or triple click, held down a hold, released a release,
and any other attribute a raw event.

A redescribe without an interview returns the plugin's current view of the node. A redescribe with an interview sends
`refresh_info`, waits for the node's `interview completed` event, reads that node from `start_listening` and publishes
it as a discovery frame, so the replicas that do not hold the session learn it too. The adapter allows two minutes for
the interview. A final interview failure answers not ready at once.

Every command awaits the adapter's answer, and a refusal or a missing answer fails the command. The host carries an
awaited command to the backend replica that holds the session, so the plugin does not forward it.

Only the backend replica that holds the adapter's session receives its frames, but a typed command is translated on
whichever replica serves the request, against the device registry the discovery frames build. The plugin therefore
observes the adapter's discovery and snapshot frames on the other replicas and applies them to its registry without
announcing devices. A replica that has not learned a device refuses a typed command for it.

## Device mapping rules

### Classification

`ZWaveCommandClassMapper.ClassifyDiscoveredDevice` tests a node's command classes in this order and takes the first
match:

| Order | The node has | Device |
|---|---|---|
| 1 | Multilevel Switch or Color Switch | Light |
| 2 | Door Lock | Lock |
| 3 | Thermostat Setpoint | Climate |
| 4 | Binary Switch | Switch |
| 5 | A `Smoke Alarm` or `CO Alarm` Notification, or a `Smoke` or `CO` Binary Sensor | Smoke and CO detector |
| 6 | A `Gas alarm` Notification | Gas detector |
| 7 | Multilevel Sensor, Binary Sensor, Notification or Meter | Sensor |
| 8 | Central Scene | Scene controller |
| 9 | None of the above | Unknown device |

The order is part of the behaviour. A node that carries a detector notification and ordinary sensors is a detector, a
node that carries scene buttons and a real load is the load (its button presses still arrive as device events), and
smoke and carbon monoxide are tested before combustible gas.

### Matching

Multilevel Sensor names match exactly (case-insensitive) first and by substring second, and the order of the substring
tests matters.

| Name | Reads as |
|---|---|
| `Particulate matter` containing `2.5` | PM2.5 |
| `Particulate matter` containing `10` | PM10 |
| `Particulate matter` otherwise | PM1 |
| A carbon dioxide name | CO2 |
| A name with `volatile organic` | VOC |
| `soil humidity` or `soil moisture` | Soil moisture |

A Meter scale is matched most specific first. A scale that counts production (`_Produced`) never shares a key with
consumption: it becomes `energy_produced`, `power_produced` and so on, as an unmapped property. `kWh` is energy. `kVAh`, `kVarh`, `kVar`, power factor and pulse counts
are not mapped. After those, `W`, `V` and `A` are power, voltage and current, matched as whole unit names (`W`, `_W_`, a
`_W` suffix) and not as substrings, so a scale such as `kVAh` never reads as voltage or current.

Z-Wave JS names a Notification value by its type (`property`) and its variable (`propertyKey`), and the two together
select the reading:

| Type | Variable | Reading |
|---|---|---|
| Access Control | Door state | Contact: 22 is open (also as 5632 regular and 5633 tilted), 23 is closed |
| Home Security | Motion sensor status | Motion |
| Home Security | Cover status | Tamper |
| Water Alarm | Sensor status | Leak |
| Home monitoring | Home occupancy status | Occupancy |
| Smoke Alarm, CO Alarm, Gas alarm | every variable | The detector's state, see below |

Any other Notification value stays in the raw state only. Z-Wave JS reports some notifications, such as glass breakage
or a moved product, as events without a value; the adapter does not forward those.

A Binary Sensor maps by its sensor type: `Door/Window` is contact, `Water` leak, `Tamper` tamper, `Glass Break`
vibration, and `Motion`, `Any`, `General Purpose` and `Aux` motion. When a node reports the same reading as a
Notification and as a Binary Sensor, the Notification counts.

A Multilevel Sensor reading in a unit Reeve does not use, such as VOC in ppm, illuminance in percent or current in
milliampere, is an unmapped property with its own unit. Formaldehyde, which Z-Wave reports in mol/m³, converts to
µg/m³.

### Several endpoints

A Reeve device has one field per reading. When several endpoints of a node report the same reading, the field shows the
lowest endpoint, and each other endpoint is an unmapped property `<reading>_ep<n>` with its own name and unit, for
example `temperature_ep2`. Smoke, carbon monoxide and gas detectors are the exception: a detection, a test, a fault or the
end of life on any endpoint counts for the device.
Binary Switch endpoints are [channels](#switch-channels) instead.

### State

Power, voltage and current can arrive on either the Multilevel Sensor or the Meter command class and share one key
each. Energy comes only from the Meter command class, and the parser converts it to watt-hours using the unit that
discovery recorded (0.12 kWh becomes 120 Wh). A Meter's scale is identified only by the readable `propertyKeyName`,
because zwave-js encodes the scale as a numeric property key and the value-update payload drops the unit. The Meter
readings of a switch are not part of its typed state.

Only the values that carry the current state are read: `currentValue` of Binary and Multilevel Switch, the components of
`currentColor`, `currentMode` of Door Lock, `mode`, `setpoint`, and `level` and `isLow` of Battery. A low battery warning holds until
the battery reports a level again. Other values of
those command classes, such as `targetValue`, `duration` or a lock's `doorStatus`, are dropped, because they would overwrite
the state.

A value of a command class the plugin does not map reaches Reeve only for an unknown device, whose raw state is the
value reported last. For any other device it is dropped, because it would replace the typed state.

Thermostat Setpoint values are keyed by their numeric setpoint type (1 heating, 2 cooling) with the readable name in
`propertyKeyName`. Each type has its own state key, `setpoint:<type>`, so a cooling report never overwrites the
heating one. The target temperature is the heating setpoint, else the cooling one, else the first type the node has,
because a setpoint write without a type is rejected. A setpoint with no type is read-only. The typed state of a
thermostat carries the mode, the current temperature and the target temperature, not a separate cooling setpoint.

Temperatures are Celsius in Reeve. The mapper converts every reading and setpoint by the unit in its own frame. The
command translator converts a Celsius setpoint to Fahrenheit, rounded to 0.1, when discovery names `°F` for it.

A lock's numeric mode maps as follows. Mode 254, an absent value and any other value are `unknown`, because the contract
requires a lock state.

| Door Lock mode | Lock state |
|---|---|
| 255 | locked |
| 0, 1, 16, 17, 32, 33 | unlocked |

A thermostat mode maps as follows. An unrecognised mode leaves the mode unset.

| Thermostat mode | Climate mode |
|---|---|
| 0 | off |
| 1, 7, 11 | heat |
| 2, 12 | cool |
| 3, 10 | auto |
| 6 | fan only |
| 8 | dry |

A detector combines the variables of its alarm notifications, so an idle maintenance report never clears a detection.

| Variable | Meaning when it is not idle |
|---|---|
| Sensor status, Combustible gas status, Toxic gas status | detected |
| Alarm status 6 (smoke, CO) | muted |
| Alarm status 3 (smoke) or 5 (gas) | test |
| Maintenance status | end of life |
| Periodic inspection status, Dust in device status | fault |

The CO alarm's Test status holds the result of the last test and never returns to idle: 1 (passed) is no fault and 2
(failed) is a fault until a test passes.

The alarm state is `critical` while anything is detected, else `warning` during a test, at end of life or with a
fault, else `normal`. Every other variable in the table returns to idle in zwave-js.

Lights are discovered, with a brightness range advertised in canonical percent (zwave-js uses 0 to 99, where 99 is 100
percent). A light's features are not controllable, its state is not converted and takes Reeve's raw path, and lights
have no command path.

### Switch channels

Positive endpoint indices with Binary Switch values become channels whose stable number and source id come from the
endpoint index. Endpoint 0, and an absent endpoint, is the root device. A root-only switch keeps its single channel
and the root command route, and when positive endpoints exist, endpoint 0 updates do not override them. The plugin
accumulates channel state by feature key before it publishes, because the host replaces the whole typed state. A
discovery snapshot fills only channels that have no reported value yet. A channel's name comes from the endpoint label,
else it is `Channel N`.

Only Binary Switch endpoints become channels. Multi-endpoint dimmers, meters and sensors stay [one device](#several-endpoints). A switch
whose Binary Switch endpoints do not include 1, for example outputs on 3 and 4, has no `channels[1]`, and Reeve records
a change like that as a breaking model change for automations that reference it.

### Commands

Only switch channels, locks and thermostats are controllable. A thermostat advertises the modes off, heat, cool and
auto, and accepts fan only and dry as commands too. The plugin translates a typed command to one or more
zwave-js value writes:

| Device | Reeve command | Z-Wave write |
|---|---|---|
| Switch | a channel's on/off | `targetValue` on Binary Switch, with the endpoint for a channel |
| Lock | locked, unlocked | Door Lock `targetMode` 255 or 0 |
| Climate | mode off, heat, cool, auto, fan only, dry | Thermostat Mode `mode` 0, 1, 2, 3, 6 or 8 |
| Climate | target, heating or cooling temperature | Thermostat Setpoint `setpoint` of the matching type |

A reported-only state, such as a jammed or unknown lock, throws instead of producing a wire value. A command
for a device type that is not controllable, or for a capability the device does not have, throws. A command for a node the plugin has not discovered throws.
Sensitivity is never available, because it needs the Configuration command class, which the adapter does not forward,
and neither is gas or CO concentration.

## Wire contracts

- Every Z-Wave wire type lives in `Reeve.Adapters.ZWave.Contracts`. New messages go there and never into the shared
  `Reeve.Adapters.Protocol` package.
- Records and enums are consumed positionally, and a plugin and an adapter of different versions talk to each other
  while an upgrade rolls out. Append new members; never insert or reorder them.
- The discovery metadata keys (`values`, `nodeId`, `productType`, `deviceClass`) are shared by adapter and plugin. If
  they drift apart, discovery silently falls back to the scalar path, which loses the device type and capability slots.
- The adapter commands are `zwave.set_value` and `zwave.control`. Control actions are `begin_inclusion`,
  `stop_inclusion`, `inclusion_status`, `grant_security_classes`, `validate_dsk_and_enter_pin` and `refresh_info`. Their
  error codes are `s2_inclusion_disabled`, `zwavejs_server_not_ready`, `unknown_node`, `protocol_error`,
  `invalid_strategy`, `inclusion_phase_mismatch`, `inclusion_already_running`, `set_value_failed`, which means that
  zwave-js or the node refused a value, and `command_timed_out`. The adapter also answers
  `unknown_command`, `invalid_payload`, `handler_error` and `unknown_action`.

## Known limitations

- Device removal does not propagate: an excluded node's device stays, unavailable, until you remove it in Reeve.
- Reeve has no action to exclude a node, rebuild routes or remove a failed node.
- Lights have no command path and no typed state.
- Window coverings are not supported: a Window Covering node is an unknown device, and a motor on Multilevel Switch is a
  light.
- The serial port must be a path under `/dev`, so a controller reached over the network cannot be used.
- The Meter mapping covers kWh, W, V and A only.
- A node confirms a refused command only when it supports Supervision. Without it, zwave-js reports the command as sent,
  and only the node's next state report shows the outcome.
- A node that answers a supervised command with "working" counts as having taken it. zwave-js does not report a later
  failure to its clients; the next state report shows it.
