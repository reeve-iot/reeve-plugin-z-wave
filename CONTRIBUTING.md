# Contributing

## Building

You need the .NET 11 SDK. The Reeve SDK packages come from nuget.org.

```bash
dotnet build ReevePluginZWave.slnx -c Release
```

Every project targets `net11.0`, so the plugin loads only into a Reeve host on .NET 11. The Reeve SDK version is set
once, as `ReeveSdkVersion` in `Directory.Build.props`; the TestKit is released with the SDK and uses the same version.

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
dotnet tool install Reeve.PluginDev --version 1.13.0 --tool-path .reeve-tools
.reeve-tools/reeve-plugindev pack --project src/Reeve.Plugins.ZWave/Reeve.Plugins.ZWave.csproj \
  --manifest reeve-plugin.json --out pack-out --version 0.0.0-dev --unsigned
```

## Testing

```bash
dotnet test ReevePluginZWave.slnx -c Release
sh tools/third-party-notices/test-os-packages.sh
```

The tests need no Z-Wave controller, no Docker and no Reeve backend. The solution holds four suites:

| Suite | What it covers |
|---|---|
| `Reeve.Adapters.ZWave.Tests` | The adapter against fakes of the zwave-js WebSocket and of the workload gateway. |
| `Reeve.Plugins.ZWave.Tests` | Classification, state parsing, command translation, inclusion flow and ingest, with `Reeve.PluginAuthoring.TestKit`. |
| `Reeve.Adapters.ZWave.SessionTests` | The adapter's workload session against the mock gateway from `Reeve.Adapters.Protocol.MockGateway`. |
| `Reeve.Adapters.ZWave.IntegrationTests` | The adapter's bridge against an in-process zwave-js stub. |

## Pull requests

Open pull requests against `main`. The CI workflow (`.github/workflows/ci.yml`) builds the solution, runs the tests and
the notices script test, and packs the plugin without a signature on every pull request and every push to `main`. It
also builds the adapter image for `linux/amd64` and `linux/arm64` without pushing it. Update the documentation and
`CHANGELOG.md` in the same pull request when behaviour, configuration or the manifest changes.

Some changes need extra care:

- Network keys travel by environment variable only. Never log them, put them in a payload or write them to a file.
- Values zwave-js marks `secret` never leave the adapter. Live value events carry no metadata, so they are filtered by
  `ZWaveSecretCommandClasses`; when you move `zwave-js`, check its generated CC values for `secret: true` and add any
  new command class there.
- Every Z-Wave wire type lives in `src/Reeve.Adapters.ZWave.Contracts`. Records are read positionally and enums by
  value, and a plugin and an adapter of different versions talk to each other while an upgrade rolls out, so append new
  members and never insert or reorder them. Add new messages there, not to `Reeve.Adapters.Protocol`.
- The [device mapping rules](docs/architecture/README.md#device-mapping-rules) are behaviour: the order of the
  classification arms, the order of substring matches and the shared power and energy keys. A change to them needs a
  test that shows the new behaviour.

Renovate keeps NuGet and npm packages, the Dockerfile base images and GitHub Actions up to date. The base images are
pinned by digest (`tag@sha256:...`) and the actions by commit SHA with the version as a comment; keep both pins when
you edit them by hand, and give the two Node stages the same digest.

## Releasing

1. Move the changes under a new version heading in `CHANGELOG.md` and give it the release date, as
   `## [X.Y.Z] - YYYY-MM-DD`. The release fails on a heading without a date.
2. Merge to `main`, then push the tag `vX.Y.Z`. The tag sets the version of both artefacts.

The Release workflow (`.github/workflows/release.yml`) runs on that tag:

1. It runs CI.
2. At the same time it builds the adapter image without a cache, natively for `linux/amd64` on `ubuntu-latest` and for
   `linux/arm64` on `ubuntu-24.04-arm`. It checks that the `REEVE_PLUGIN_SIGNING_KEY` secret is the Reeve publisher key (ML-DSA-65).
   When both images are built and the key is right, it writes the OCI image index that lists both images, stamps the
   index digest into a copy of `reeve-plugin.json`, and packs the plugin with `reeve-plugindev pack`, signed under the
   `reeve` signer label. It then checks that the packed manifest carries the version, the signer, the digest, a
   signature on every build and the `minSdkVersion` floor.
3. It extracts the `## [X.Y.Z]` section of `CHANGELOG.md` and fails when its heading has no date or the section is
   empty.
4. When CI, the build and the notes have all passed, it pushes both images by digest, then that exact index as
   `ghcr.io/reeve-iot/reeve-plugin-z-wave/zwave-adapter:X.Y.Z` (so the registry holds no per-architecture tag and the
   index digest is the one the plugin names), and the plugin to
   `ghcr.io/reeve-iot/reeve-plugin-z-wave:X.Y.Z`. It pushes nothing when the plugin version already exists, and it
   stops when the image version already holds a different digest.
5. It creates the GitHub Release, with the `CHANGELOG.md` section as its notes.

The signing secret must hold the Reeve publisher ML-DSA-65 key in PEM form; the workflow compares its public half with the
publisher's. The plugin and the image always share a version. A published version is never replaced: to correct a
bad release, publish the next version. Packages that ghcr.io creates on a first push are private, so on the first
release make both packages public in the organisation's package settings. The two per-architecture images appear
there as untagged versions of the adapter package; the tagged index needs them, so never delete untagged versions.
