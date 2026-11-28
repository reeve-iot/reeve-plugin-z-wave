# FAQ

## Problems

### `zwave-js-server` does not start

The Node subprocess exited, or did not listen within the ready timeout. The adapter logs
`zwave-js-server subprocess exited code=<n>` or `zwave-js-server did not begin listening on port <port> within <n>s`, and Reeve shows
`subprocess_exited_code_<n>` or `subprocess_did_not_become_ready` as the adapter's last error. Three crashes within 60 s
(by default) put the adapter in a crash loop: it logs `zwave-js-server crash loop detected` and reports `Degraded`. The
supervisor keeps restarting the server with growing backoff, and the crash loop clears once the crashes are older than
the window.

Check that the cache directory is writable, that the serial device is visible inside the container, and read the Node
process's own output in the container log (`kubectl logs` or `docker logs`), where every line is prefixed with
`zwave-js-server:`.

### The controller is not detected

The Node process logs `Failed to open the serial port`. The device is usually missing in the container, or the
container's user cannot read it.

Confirm that the host's udev rules expose the device with the right permissions and that the `serialPort` parameter
names it. Use a stable `/dev/serial/by-id/...` path, not `/dev/ttyUSB0`. The adapter runs as root; do not force it to
run as another user.

### The adapter never starts, or runs on the wrong node

The workload is not pinned to the node that holds the controller, so it landed where no serial device exists.

Label the node (`kubectl label node <node> reeve-iot.dev/has-zwave-radio=true`) and keep the `nodeSelector` parameter
pointing at it.

### The log says `keys_changed_requires_reinclude`

The configured network keys differ from the ones the adapter last started with. It compares a one-way hash.

If the change was deliberate, every securely paired node is now unreachable and has to be included again. If not,
restore the previous keys and restart the adapter.

### Secure inclusion is refused with `s2_inclusion_disabled`

At least one of the four network keys is missing or is not exactly 32 hexadecimal characters. The adapter's refusal is
authoritative, and it counts in `reeve_zwave_s2_disabled_rejections_total`.

Supply all four valid keys, or choose insecure inclusion.

### The adapter shows offline, or the session drops

The gateway marks the adapter offline when its session heartbeats stop. The adapter reconnects with backoff and sends
its whole snapshot again, so recovery needs no action. If it never reconnects, the gateway URL is wrong (the adapter
refuses to start when it is missing or not a `ws://` or `wss://` URL) or the per-instance token is not valid.

Check the URL and the token. `GET /healthz` on port 8081 inside the container returns 503 unless the subprocess is
healthy and its WebSocket is connected.

### An excluded node is still listed in Reeve

Exclusion never deletes a device. The adapter reports the excluded node and the plugin marks its device unavailable. An
exclusion made while the adapter had no session with Reeve is not reported, so that device keeps its last availability.

Remove the device in Reeve. Reeve itself cannot exclude a node.

### A new node does not appear after inclusion

The **Add a Z-Wave device** action finishes when the controller adds the node. The device appears only once the node's
interview finishes, which can take minutes for a battery device that sleeps.

Wake the device, since most have a button for it, and wait for the interview. If the action ended with an error, the
controller did not add the node: run it again.

### The Add a Z-Wave device action says the adapter has no live session on this server

The adapter is offline, or on a backend with several replicas its session is held by another replica. The action waits
for the adapter's answers, and only the replica that holds the session receives them.

Check that the adapter is online, then start the action again.

### A device appears as unknown, with raw state only

Either the node has no command class the plugin maps, or its discovery frame arrived without the value descriptors, so
the plugin could not classify it. In the second case the plugin logs it once per instance, at debug level.

Run a redescribe with an interview, and check that the plugin and the adapter come from the same release.

### A dimmer or light shows raw values and cannot be controlled

Multilevel Switch and Color Switch nodes are discovered as lights, but the plugin neither parses their state nor sends
commands to them, so they are not controllable.

Light control is not available. A node that has a Multilevel Switch or Color Switch is always classified as a light,
even when it also has a Binary Switch.

### A switch has no `channels[1]`

Only Binary Switch endpoints become channels. A switch whose Binary Switch endpoints do not include 1, such as outputs
on 3 and 4, has channels 3 and 4 but no channel 1. Reeve records a change like that as a breaking model change and
reports the automations that reference the old channels.

Update the automations to the channels the device has.

## Questions

### Can I run more than one adapter?

One adapter per controller, on the node that holds it. Two adapters on one controller would fight over the serial
device.

### Can I run without network keys?

Yes. The adapter starts and runs insecure, and refuses secure inclusion with `s2_inclusion_disabled`.

### Can I change the keys?

Not in place. Changing them means including every securely paired node again.

### Where is the controller's network backed up?

The network state is inside the controller, and the adapter makes no backup of it. The adapter's cache volume holds
only the zwave-js cache. Losing it makes zwave-js interview every node again but orphans nothing.

### Which energy and power units are supported?

Meter readings in kWh, W, V and A. Other units, such as kVAh and power factor, are not mapped.

### Which devices can I control?

Switches, including each channel of a multi-endpoint switch, door locks and thermostats. Everything else is read-only.
See [device mapping rules](architecture/README.md#device-mapping-rules).
