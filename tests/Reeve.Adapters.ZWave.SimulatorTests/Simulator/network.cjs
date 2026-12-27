"use strict";

const { randomBytes } = require("node:crypto");
const { createInterface } = require("node:readline");

module.exports.default = ({ require: requireFromZwaveJs }) => {
	const cc = requireFromZwaveJs("@zwave-js/cc");
	const { CommandClasses, SecurityClass, dskToString } = requireFromZwaveJs("@zwave-js/core");
	const { AddNodeStatus, AddNodeToNetworkRequest, AddNodeToNetworkRequestStatusReport, AddNodeType } = requireFromZwaveJs("@zwave-js/serial/serialapi");
	const { createMockZWaveRequestFrame } = requireFromZwaveJs("@zwave-js/testing");

	const Notification = { Smoke: 1, CarbonMonoxide: 2, Water: 5, AccessControl: 6, HomeSecurity: 7, Gas: 18, HomeMonitoring: 22 };
	const Sensor = {
		AirTemperature: 1, Illuminance: 3, Power: 4, Humidity: 5, Voltage: 15, Current: 16, CarbonDioxide: 17, Ultraviolet: 27,
		Loudness: 30, Pm25: 35, Formaldehyde: 36, Voc: 39, SoilHumidity: 41, Pm10: 59, Pm1: 86,
	};
	const readings = {
		[Sensor.AirTemperature]: 21.5, [Sensor.Illuminance]: 320, [Sensor.Power]: 12.5, [Sensor.Humidity]: 48,
		[Sensor.Voltage]: 230.1, [Sensor.Current]: 0.05, [Sensor.CarbonDioxide]: 612, [Sensor.Ultraviolet]: 3,
		[Sensor.Loudness]: 41, [Sensor.Pm25]: 7, [Sensor.Formaldehyde]: 0.000001, [Sensor.Voc]: 0.4, [Sensor.SoilHumidity]: 33,
		[Sensor.Pm10]: 11, [Sensor.Pm1]: 4,
	};

	const emit = (message) => process.stdout.write(`@simulator ${JSON.stringify(message)}\n`);

	const supports = (ccId, version, capabilities = {}) => ({ ccId, version, isSupported: true, ...capabilities });
	const secured = (ccId, version, capabilities = {}) => supports(ccId, version, { secure: true, ...capabilities });
	const common = (version = 3) => [
		supports(CommandClasses.Version, version),
		supports(CommandClasses["Manufacturer Specific"], 2),
		supports(CommandClasses["Z-Wave Plus Info"], 2),
	];
	const battery = () => supports(CommandClasses.Battery, 1);
	const multilevelSensor = (sensors) => supports(CommandClasses["Multilevel Sensor"], 11, {
		sensors: Object.fromEntries(sensors.map(([type, ...supportedScales]) => [type, { supportedScales }])),
		getValue: (type) => readings[type],
	});
	const notification = (notificationTypesAndEvents) =>
		supports(CommandClasses.Notification, 8, { supportsV1Alarm: false, notificationTypesAndEvents });
	const setpoints = (scale, minValue, maxValue, types) => supports(CommandClasses["Thermostat Setpoint"], 3, {
		setpoints: Object.fromEntries(types.map(([type, defaultValue]) => [type, { minValue, maxValue, defaultValue, scale }])),
	});
	const thermostatMode = () => supports(CommandClasses["Thermostat Mode"], 3, { supportedModes: [0, 1, 2, 3, 6, 8] });
	const consumed = { 0: 0.12, 2: 35, 4: 229.5, 5: 0.15 };
	const produced = { 0: 0.95, 2: 3000 };
	const meter = () => supports(CommandClasses.Meter, 4, {
		meterType: 1, supportedScales: [0, 2, 4, 5], supportedRateTypes: [1], supportsReset: true,
		getValue: (scale) => consumed[scale],
	});
	const bidirectionalMeter = () => supports(CommandClasses.Meter, 4, {
		meterType: 1, supportedScales: [0, 2], supportedRateTypes: [1, 2], supportsReset: true,
		getValue: (scale, rateType) => (rateType === 2 ? produced : consumed)[scale],
	});
	const doorLock = (support) => support(CommandClasses["Door Lock"], 4);
	const userCode = (support) => support(CommandClasses["User Code"], 1, { numUsers: 2 });

	const answersQueriesTheMockLeavesOpen = {
		handleCC(controller, self, received) {
			const nodeId = controller.ownNodeId;
			if (received instanceof cc.BatteryCCGet) {
				return { action: "sendCC", cc: new cc.BatteryCCReport({ nodeId, level: 87 }) };
			}
			if (received instanceof cc.CentralSceneCCSupportedGet) {
				return {
					action: "sendCC",
					cc: new cc.CentralSceneCCSupportedReport({
						nodeId, sceneCount: 4, supportsSlowRefresh: false,
						supportedKeyAttributes: { 1: [0, 1, 2, 3, 4], 2: [0, 1, 2, 3, 4], 3: [0, 1, 2, 3, 4], 4: [0, 1, 2, 3, 4] },
					}),
				};
			}
			if (received instanceof cc.CentralSceneCCConfigurationGet) {
				return { action: "sendCC", cc: new cc.CentralSceneCCConfigurationReport({ nodeId, slowRefresh: false }) };
			}
			if (received instanceof cc.NotificationCCGet) {
				return {
					action: "sendCC",
					cc: new cc.NotificationCCReport({
						nodeId, notificationType: received.notificationType, notificationEvent: 0, notificationStatus: 0xff,
					}),
				};
			}
		},
	};

	const switchKey = (received) => `switch:${received.endpointIndex}`;
	const setpointKey = (type) => `setpoint:${type}`;

	const appliesAndRecordsCommands = {
		handleCC(controller, self, received) {
			const nodeId = controller.ownNodeId;
			if (received instanceof cc.BinarySwitchCCSet) {
				self.state.set(switchKey(received), received.targetValue);
				emit({ event: "command", node: self.id, commandClass: "Binary Switch", endpoint: received.endpointIndex, value: received.targetValue });
				return { action: "ok" };
			}
			if (received instanceof cc.BinarySwitchCCGet) {
				return { action: "sendCC", cc: new cc.BinarySwitchCCReport({ nodeId, currentValue: self.state.get(switchKey(received)) ?? false }) };
			}
			if (received instanceof cc.ThermostatSetpointCCSet) {
				const limits = self.getCCCapabilities(CommandClasses["Thermostat Setpoint"], received.endpointIndex).setpoints[received.setpointType];
				if (!limits || received.value < limits.minValue || received.value > limits.maxValue) return { action: "fail" };
				self.state.set(setpointKey(received.setpointType), received.value);
				emit({
					event: "command", node: self.id, commandClass: "Thermostat Setpoint", endpoint: received.endpointIndex,
					setpointType: received.setpointType, scale: received.scale, value: received.value,
				});
				return { action: "ok" };
			}
			if (received instanceof cc.ThermostatSetpointCCGet) {
				const limits = self.getCCCapabilities(CommandClasses["Thermostat Setpoint"], received.endpointIndex).setpoints[received.setpointType];
				if (!limits) return;
				return {
					action: "sendCC",
					cc: new cc.ThermostatSetpointCCReport({
						nodeId, type: received.setpointType, scale: limits.scale === "°F" ? 1 : 0,
						value: self.state.get(setpointKey(received.setpointType)) ?? limits.defaultValue,
					}),
				};
			}
			if (received instanceof cc.ThermostatModeCCSet) {
				emit({ event: "command", node: self.id, commandClass: "Thermostat Mode", endpoint: received.endpointIndex, value: received.mode });
			}
			if (received instanceof cc.DoorLockCCOperationSet) {
				emit({
					event: "command", node: self.id, commandClass: "Door Lock", endpoint: received.endpointIndex, value: received.mode,
					securelyReceived: received.isEncapsulatedWith(CommandClasses["Security 2"]),
				});
			}
		},
	};

	const keyExchangeRetry = "keyExchangeRetry";
	const keyExchangeRetryMs = 1000;
	const repeatsItsKeyConfirmationUntilTheControllerAnswers = {
		handleCC(controller, self, received) {
			if (received instanceof cc.Security2CCPublicKeyReport && received.includingNode && !self.state.has(keyExchangeRetry)) {
				const receivedAgain = createMockZWaveRequestFrame(received, { ackRequested: false });
				self.state.set(keyExchangeRetry, setInterval(() => self.onControllerFrame(receivedAgain).catch(() => {}), keyExchangeRetryMs));
			}
			if (received instanceof cc.Security2CCKEXReport && received.echo) clearInterval(self.state.get(keyExchangeRetry));
		},
	};

	const behaviors = [answersQueriesTheMockLeavesOpen, appliesAndRecordsCommands, repeatsItsKeyConfirmationUntilTheControllerAnswers];
	const node = (id, commandClasses, extra = {}) => ({
		id,
		capabilities: { txDelay: 1, manufacturerId: 0xfff0, productType: 0x0001, productId: id, commandClasses: [...common(), ...commandClasses], ...extra },
		behaviors,
	});

	const nodes = [
		node(2, [
			supports(CommandClasses["Multilevel Switch"], 4, { primarySwitchType: 2, defaultValue: 40 }),
			supports(CommandClasses["Central Scene"], 3),
		]),
		node(3, [supports(CommandClasses["Color Switch"], 3, { colorComponents: { 2: 10, 3: 20, 4: 30 } })]),
		node(4, [supports(CommandClasses["Binary Switch"], 2), meter()]),
		node(5, [supports(CommandClasses["Binary Switch"], 2), supports(CommandClasses["Multi Channel"], 4)], {
			endpoints: [1, 2, 3].map(() => ({ commandClasses: [supports(CommandClasses["Binary Switch"], 2)] })),
		}),
		node(9, [
			multilevelSensor([
				[Sensor.AirTemperature, 0], [Sensor.Illuminance, 1], [Sensor.Power, 0], [Sensor.Humidity, 0], [Sensor.Voltage, 0],
				[Sensor.Current, 0], [Sensor.CarbonDioxide, 0], [Sensor.Ultraviolet, 0], [Sensor.Loudness, 0], [Sensor.Pm25, 1],
				[Sensor.Formaldehyde, 0], [Sensor.Voc, 1], [Sensor.SoilHumidity, 0], [Sensor.Pm10, 1], [Sensor.Pm1, 0],
			]),
		]),
		node(10, [notification({ [Notification.HomeSecurity]: [3, 8] }), battery()], {
			manufacturerId: 0x0086, productType: 0x0002, productId: 0x0064,
		}),
		node(11, [notification({ [Notification.AccessControl]: [22, 23] }), battery()]),
		node(12, [notification({ [Notification.Water]: [2] }), battery()]),
		node(13, [notification({ [Notification.Smoke]: [2, 3, 4, 6, 7], [Notification.CarbonMonoxide]: [2, 3, 5] }), battery()]),
		node(14, [notification({ [Notification.Gas]: [2, 6] })]),
		node(15, [notification({ [Notification.HomeMonitoring]: [2] })]),
		node(16, [supports(CommandClasses["Binary Sensor"], 2, { supportedSensorTypes: [6, 8, 10, 12] })]),
		node(17, [meter()]),
		node(18, [supports(CommandClasses["Central Scene"], 3), battery()]),
		node(19, [supports(CommandClasses["Sound Switch"], 2, { defaultToneId: 1, defaultVolume: 50, tones: [{ name: "Bell", duration: 2 }] })]),
		node(20, [supports(CommandClasses["Binary Switch"], 2)]),
		node(21, [bidirectionalMeter()]),
		node(22, [supports(CommandClasses["Multi Channel"], 4)], {
			endpoints: [1, 2].map(() => ({ commandClasses: [multilevelSensor([[Sensor.AirTemperature, 0]])] })),
		}),
		node(23, [multilevelSensor([[Sensor.AirTemperature, 0, 1]])]),
	];
	const celsiusThermostat = (id) => node(id, [thermostatMode(), setpoints("°C", 5, 35, [[1, 20], [2, 26]]), multilevelSensor([[Sensor.AirTemperature, 0]])]);
	const fahrenheitThermostat = (id) => node(id, [supports(CommandClasses.Supervision, 1), thermostatMode(), setpoints("°F", 40, 95, [[1, 68], [2, 78]])]);
	const lock = (id) => node(id, [doorLock(supports), userCode(supports), battery()]);
	nodes.push(lock(6), celsiusThermostat(7), fahrenheitThermostat(8), lock(24), celsiusThermostat(25), fahrenheitThermostat(26));
	const sleepingSensor = 27;
	nodes.push(node(sleepingSensor, [supports(CommandClasses["Wake Up"], 2), multilevelSensor([[Sensor.AirTemperature, 0]])], { isListening: false, isFrequentListening: false }));
	const simulatedNodes = (process.env.SIMULATED_NODES ?? "").split(",").filter(Boolean).map(Number);

	const joining = {
		"plain switch": (id) => ({ id, capabilities: { ...node(id, [supports(CommandClasses["Binary Switch"], 2)]).capabilities } }),
		"secure lock": (id) => ({
			id,
			capabilities: {
				...node(id, [
					supports(CommandClasses["Security 2"], 1), supports(CommandClasses.Supervision, 1),
					doorLock(secured), userCode(secured), secured(CommandClasses.Battery, 1),
				]).capabilities,
				securityClasses: new Set([SecurityClass.S2_AccessControl]),
				txDelay: 10,
			},
		}),
	};

	const send = async (controller, nodeId, endpoint, name, options) => {
		const from = controller.nodes.get(nodeId);
		if (options.eventParameters) options.eventParameters = Uint8Array.from(options.eventParameters);
		let report = new cc[name]({ nodeId: controller.ownNodeId, endpointIndex: 0, ...options });
		if (endpoint > 0) {
			report = new cc.MultiChannelCCCommandEncapsulation({ nodeId: controller.ownNodeId, encapsulated: report, destination: 0 });
			report.endpointIndex = endpoint;
		}
		await from.sendToController(createMockZWaveRequestFrame(report, { ackRequested: false }));
	};

	const operations = {
		report: (controller, { node: nodeId, endpoint = 0, commandClass, options }) =>
			send(controller, nodeId, endpoint, commandClass, options),
		power: (controller, { node: nodeId, powered }) => {
			controller.nodes.get(nodeId).autoAckControllerFrames = powered;
		},
		join: (controller, { node: nodeId, device }) => {
			controller.nodePendingInclusion = {
				...joining[device](nodeId),
				setup: (created) => {
					created.defineBehavior(...behaviors);
					const dsk = dskToString(created.ecdhKeyPair.publicKey.slice(0, 16));
					emit({ event: "joining", node: nodeId, dsk, pin: dsk.slice(0, 5) });
				},
			};
		},
	};

	const startOfFrame = 0x01;
	let unread = Buffer.alloc(0);
	const splitsTcpChunksIntoSerialFrames = {
		onHostData(controller, chunk) {
			unread = Buffer.concat([unread, chunk]);
			while (unread.length > 0) {
				if (unread[0] !== startOfFrame) {
					void controller.serialOnData(unread[0]);
					unread = unread.subarray(1);
					continue;
				}
				const frameLength = unread.length > 1 ? unread[1] + 2 : Infinity;
				if (unread.length < frameLength) break;
				void controller.serialOnData(Uint8Array.from(unread.subarray(0, frameLength)));
				unread = unread.subarray(frameLength);
			}
			return true;
		},
	};

	const controllerInclusionState = "inclusionState";
	const answersAStopWithoutARunningInclusion = {
		async onHostMessage(controller, message) {
			if (!(message instanceof AddNodeToNetworkRequest) || message.addNodeType !== AddNodeType.Stop) return false;
			if (controller.state.get(controllerInclusionState)) return false;
			if (message.callbackId !== 0) {
				await controller.sendMessageToHost(
					new AddNodeToNetworkRequestStatusReport({ callbackId: message.callbackId, status: AddNodeStatus.Failed }),
				);
			}
			return true;
		},
	};

	const reportsItsInclusionMode = {
		onHostMessage(controller, message) {
			if (message instanceof AddNodeToNetworkRequest) {
				emit({ event: "inclusion", open: message.addNodeType !== AddNodeType.Stop });
			}
			return false;
		},
	};

	const placeholderKeysReplacedByTheKeyExchange = {
		S2_AccessControl: randomBytes(16), S2_Authenticated: randomBytes(16), S2_Unauthenticated: randomBytes(16), S0_Legacy: randomBytes(16),
	};

	const survivesAHostThatIsGone = (controller) => {
		const expectHostACK = controller.expectHostACK.bind(controller);
		controller.expectHostACK = (...expected) => expectHostACK(...expected).catch(() => undefined);
	};

	return {
		controller: {
			behaviors: [reportsItsInclusionMode, splitsTcpChunksIntoSerialFrames, answersAStopWithoutARunningInclusion],
			securityKeys: placeholderKeysReplacedByTheKeyExchange,
		},
		nodes: nodes.filter(({ id }) => (simulatedNodes.length === 0 ? id !== sleepingSensor : simulatedNodes.includes(id))),
		onInit(controller) {
			survivesAHostThatIsGone(controller);
			createInterface({ input: process.stdin }).on("line", async (line) => {
				const { id, operation, ...request } = JSON.parse(line);
				try {
					await operations[operation](controller, request);
					emit({ event: "done", id });
				} catch (error) {
					emit({ event: "failed", id, message: String(error?.stack ?? error) });
				}
			}).on("close", () => process.exit(0));
		},
	};
};
