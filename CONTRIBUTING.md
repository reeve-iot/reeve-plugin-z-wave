# Contributing

## Building

You need the .NET 11 SDK. The Reeve SDK packages come from nuget.org.

```bash
dotnet build ReevePluginZWave.slnx -c Release
```

Every project targets `net11.0`, so the plugin loads only into a Reeve host on .NET 11. The Reeve SDK version is set
once, as `ReeveSdkVersion` in `Directory.Build.props`, and the TestKit's as `ReeveTestKitVersion`.

The plugin, the adapter and the contracts build with the trim and AOT analyzers, and their warnings fail the build.
Serialize JSON through the assembly's source-generated context (`ZWavePluginJson`, `ZWaveAdapterJson` or
`ZwaveJsJson`), and add a type you serialize as `object` to that context.

### Names and versions

`reeve-plugin.json` and the code agree on three names: `pluginTypeId` `zwave`, `dllAssetName` equal to the plugin's
`AssemblyName` (`Reeve.Plugins.ZWave`), and the workload id `zwave-adapter` (`ZWavePlugin.AdapterWorkloadId`). Keep
`<EnableDynamicLoading>true</EnableDynamicLoading>` on the plugin project: without it the build emits no `.deps.json`,
and Reeve cannot resolve the plugin's dependencies.

A host refuses a plugin built against a newer SDK than its own. When you move `ReeveSdkVersion`, set `minSdkVersion`
in `reeve-plugin.json` and `PLUGINDEV_VERSION` in `.github/workflows/ci.yml` and `release.yml` to the same version, and
release again. Renovate leaves the `Reeve.*` packages and the .NET major version to you.

### Adapter image

The build context is the repository root. The image needs network access for `npm ci`.

```bash
docker buildx build -f src/Reeve.Adapters.ZWave/Dockerfile --load -t zwave-adapter:dev .
```

The Dockerfile publishes the worker, installs the pinned `@zwave-js/server` from `package-lock.json` with `npm ci`, and
assembles both onto an Alpine ASP.NET image with the Node binary from the Node stage. The `node:alpine` image for
`linux/arm64` carries no Node.js `LICENSE`, so a copy-only stage takes it from the `linux/amd64` image of the same tag;
keep its tag equal to the Node stage's. The runtime versions of `zwave-js` and `@zwave-js/server` are pinned in
`src/Reeve.Adapters.ZWave/package.json`. Both Alpine-based stages are pinned to the same Alpine release (`-alpine3.24`),
because the Node binary is copied from one to the other and both link against musl. Move the three tags together. Pass
`--build-arg VERSION=<version>` to set the version the adapter reports to Reeve; the release workflow does this from the
tag.

The image build writes the notices described in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and fails when a
package's licence cannot be reproduced. A new npm or NuGet package in the adapter needs a licence text the generator can
reproduce, and a new Alpine package needs `tools/third-party-notices/alpine-licenses/<SPDX-id>.txt`.

### Plugin package

`reeve-plugindev pack`, from the `Reeve.PluginDev` dotnet tool, publishes the plugin, strips the assemblies the host
provides and writes the release manifest and layer:

```bash
dotnet tool install Reeve.PluginDev --version 1.16.0 --tool-path .reeve-tools
.reeve-tools/reeve-plugindev pack --project src/Reeve.Plugins.ZWave/Reeve.Plugins.ZWave.csproj \
  --manifest reeve-plugin.json --out pack-out --version 0.0.0-dev --unsigned
```

## Testing

```bash
dotnet test ReevePluginZWave.slnx -c Release
sh tools/third-party-notices/test-os-packages.sh
```

These tests need no Z-Wave controller, no Docker and no Reeve backend. The solution holds four suites:

| Suite | What it covers |
|---|---|
| `Reeve.Adapters.ZWave.Tests` | The adapter against fakes of the zwave-js WebSocket and of the workload gateway. |
| `Reeve.Plugins.ZWave.Tests` | Classification, state parsing, command translation, inclusion flow and ingest, with `Reeve.PluginAuthoring.TestKit`. |
| `Reeve.Adapters.ZWave.SessionTests` | The adapter's workload session against the mock gateway from `Reeve.Adapters.Protocol.MockGateway`. |
| `Reeve.Adapters.ZWave.IntegrationTests` | The adapter's bridge against an in-process zwave-js stub. |

### Simulated Z-Wave network

`tests/Reeve.Adapters.ZWave.SimulatorTests` proves the whole chain without a controller. It is not in the solution,
because it needs Node.js 20 or later on the `PATH` and installs the adapter's npm bundle from `package-lock.json` on its
first build:

```bash
dotnet test tests/Reeve.Adapters.ZWave.SimulatorTests -c Release
```

The suite starts the mock controller that `zwave-js` ships (`bin/mock-server.cjs`), the adapter as its own process with
the real `zwave-js-server`, and the plugin in the TestKit harness behind the mock workload gateway. The adapter connects
to the mock controller through its ordinary serial port setting, as `tcp://127.0.0.1:<port>`, so it has no simulator
option; Reeve accepts only a path under `/dev` for that parameter. The network keys are random for each run.

`Simulator/network.cjs` describes the nodes and takes instructions from the tests over standard input. It also works
around what the mock server lacks: it splits TCP chunks into serial frames, answers Battery and Central Scene queries,
keeps the state of each endpoint, and repeats the S2 key confirmation until the PIN is entered, as a device does. Most
tests share one network; the ones that stop the adapter or unplug the controller start a small network of their own.

To run the same suite against an image, name it in `ZWAVE_ADAPTER_IMAGE`:

```bash
ZWAVE_ADAPTER_IMAGE=zwave-adapter:dev dotnet test tests/Reeve.Adapters.ZWave.SimulatorTests -c Release
```

## Pull requests

Open pull requests against `main`. The CI workflow (`.github/workflows/ci.yml`) builds the solution, runs the tests and
the notices script test, and packs and validates the plugin without a signature on every pull request and every push to
`main`. It also builds the adapter image for `linux/amd64` and `linux/arm64` without pushing it, and runs the simulator
suite against each image. Update the documentation and
`CHANGELOG.md` in the same pull request when behaviour, configuration or the manifest changes.

Some changes need extra care:

- Network keys travel by environment variable only. Never log them, put them in a payload or write them to a file.
- Values zwave-js marks `secret` never leave the adapter. Live value events carry no metadata, so they are filtered by
  `ZWaveSecretCommandClasses`; when you move `zwave-js`, check its generated CC values for `secret: true` and add any
  new command class there. Then run the [simulator suite](#simulated-z-wave-network).
- Every Z-Wave wire type lives in `src/Reeve.Adapters.ZWave.Contracts`. Records are read positionally and enums by
  value, and a plugin and an adapter of different versions talk to each other while an upgrade rolls out, so append new
  members and never insert or reorder them. Add new messages there, not to `Reeve.Adapters.Protocol`.
- The [device mapping rules](docs/architecture/README.md#device-mapping-rules) are behaviour: the order of the
  classification arms, the order of substring matches and the shared power and energy keys. A change to them needs a
  test that shows the new behaviour.

Renovate keeps NuGet and npm packages, the Dockerfile base images and GitHub Actions up to date. The base images are
pinned by digest (`tag@sha256:...`) and the actions by commit SHA with the version as a comment; keep both pins when
you edit them by hand, and give the two Node stages the same digest.

## SonarQube Cloud

The `CI` workflow also uploads a SonarQube Cloud analysis when the `SONAR_TOKEN` secret is present. The project uses the
built-in **Sonar way comprehensive** quality profile, and everything else about the analysis lives in
`.github/sonarqube/SonarQube.Analysis.xml`, which the scanner reads through `/s:`: the coverage
settings and the rules the repository turns off. SonarQube Cloud raises only rules scoped to test code in the test
projects.

No method may exceed a cognitive complexity of 15 (S3776). The rule is on in SonarQube Cloud and reports on the pull
request; split the method rather than raising the limit.

| Rule | Why it is off |
|---|---|
| S108 empty block | An empty `catch` of a named exception is the deliberate form here, and the rule asks for a comment, which the code does not carry. Swallowing a generic exception is still caught by S2486. |
| S3267 loop to LINQ | A plain loop is kept where it allocates less; the choice is not a defect. |
| S3358 nested ternary | Style only. |
| S2325 could be static | Duplicates CA1822, which the build already reports. |
| S3265 bitwise on a non-flags enum | Some external APIs compose values of a non-flags enum by bitwise or. |
| S1994 loop counter not in the condition | Flags the `for (var attempt = 1; ; attempt++)` retry form. |
| S3871 exception type not public | Internal exceptions that never leave the assembly are deliberate. |
| S1075 hard-coded path | Flags documented default paths and URIs. |
| S2094 empty class | Flags marker types. |
| S2699 test without an assertion | Tests prove behaviour through awaited signals and shared helpers that the rule does not recognise. |
| S3236 caller information passed explicitly | A guard on a member of an argument passes the argument's name, so `ParamName` names a parameter, as S3928 asks. |
| S6667 exception not passed to the log call | An expected condition, such as a timeout the code waits for or a lost race, is logged as a sentence; its stack trace says nothing. |
| S107 too many parameters | Constructors take their injected dependencies, and internal helpers take the state they work on explicitly. A parameter object made only to lower the count adds a type without making the code clearer. |
| S7679 shell function parameters assigned to locals | Style only; short functions read `$1` directly. |

A rule is turned off here, with its reason in this table, never in the SonarQube Cloud quality profile. A single
finding that is wrong, or one the code keeps on purpose, is marked as a false positive or won't fix in SonarQube Cloud.

## Releasing

1. Move the changes under a new version heading in `CHANGELOG.md` and give it the release date, as
   `## [X.Y.Z] - YYYY-MM-DD`. The release fails on a heading without a date.
2. Merge to `main`, then push the tag `vX.Y.Z` on that commit. The release fails when the tagged commit is not on
   `main`. The tag sets the version of both artefacts.

The Release workflow (`.github/workflows/release.yml`) runs on that tag:

1. It checks that the tagged commit is on `main`, then runs CI.
2. At the same time it builds the adapter image without a cache, natively for `linux/amd64` on `ubuntu-latest` and for
   `linux/arm64` on `ubuntu-24.04-arm`. When both images are built, a job in the `release` environment checks that the
   `REEVE_PLUGIN_SIGNING_KEY` secret is the Reeve publisher key, writes the OCI image index that lists both
   images, stamps the index digest into a copy of `reeve-plugin.json`, and packs the plugin with `reeve-plugindev pack`, signed under the
   `reeve` signer label. It then checks that the packed manifest carries the version, the signer, the digest, a
   signature on every build and the `minSdkVersion` floor.
3. It extracts the `## [X.Y.Z]` section of `CHANGELOG.md` and fails when its heading has no date or the section is
   empty.
4. When CI, the build and the notes have all passed, it pushes both images by digest, then that exact index as
   `ghcr.io/reeve-iot/reeve-plugin-z-wave/zwave-adapter:X.Y.Z` (so the registry holds no per-architecture tag and the
   index digest is the one the plugin names), and the plugin to
   `ghcr.io/reeve-iot/reeve-plugin-z-wave:X.Y.Z`. It pushes nothing when the plugin version already exists, and it
   stops when the image version already holds a different digest.
5. It checks that both packages pull anonymously, then creates the GitHub Release, with the `CHANGELOG.md`
   section as its notes.

The signing secret must hold the Reeve publisher's ML-DSA-65 key in PEM form; the workflow compares its public half
with the publisher's. The plugin and the image always share a version. A published version is never replaced: to correct a
bad release, publish the next version. Packages that ghcr.io creates on a first push are private, so on the first
release the anonymous pull check fails: make both packages public in the organisation's package settings and re-run the
failed job. The two per-architecture images appear there as untagged versions of the adapter package; the tagged index needs them, so never delete untagged versions.
