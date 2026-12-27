# CLAUDE.md

This file guides Claude Code and contributors working in this repository. [README.md](README.md) introduces the
integration, [CONTRIBUTING.md](CONTRIBUTING.md) covers building, testing and releasing, and [docs/](docs/README.md)
holds the operations guide, the FAQ and the architecture.

## What this repository is

The Z-Wave integration for Reeve: an in-process plugin and an adapter image, released together. The adapter is a .NET
worker that supervises a bundled `zwave-js-server`; Reeve deploys it from the plugin's `zwave-adapter` workload. The platform lives in [reeve-iot/reeve](https://github.com/reeve-iot/reeve)
and carries no Z-Wave code. This repository compiles only against the published Reeve packages, never against the
backend source tree.

## Build and test

```bash
dotnet build ReevePluginZWave.slnx -c Release
dotnet test ReevePluginZWave.slnx -c Release
sh tools/third-party-notices/test-os-packages.sh
```

None of these needs Docker, a controller or a backend. CONTRIBUTING.md covers the image build, the plugin package and
the [simulator suite](CONTRIBUTING.md#simulated-z-wave-network), which proves the chain against zwave-js itself: run it
after a change to the adapter, the mapping rules or the npm bundle.

## Packages and versions

Every .NET package comes from nuget.org with an explicit version. One `ReeveSdkVersion` in `Directory.Build.props`
covers the Reeve packages, and a host refuses a plugin built against a newer SDK than its own. Moving the pin also moves
`minSdkVersion` and the `Reeve.PluginDev` version, as [CONTRIBUTING.md](CONTRIBUTING.md#names-and-versions)
describes.

## Rules to read before changing code

Every Z-Wave wire type lives in `Reeve.Adapters.ZWave.Contracts`, never in the shared adapter protocol package. Plugin
and adapter of different versions talk to each other during an upgrade, so records and enums grow only by appending.
The device mapping rules are behaviour: read [docs/architecture](docs/architecture/README.md#device-mapping-rules)
before changing the mapper or the state parser. Network keys travel by environment variable only and are never logged,
put in a payload or written to a file; values that zwave-js marks secret never leave the adapter.
[CONTRIBUTING.md](CONTRIBUTING.md#pull-requests) lists the changes that need extra care, including what to check when
`zwave-js` moves.

## Engineering principles

Refuse rare cases instead of building mechanisms for them. Before adding a fallback, recovery path, compatibility shim
or tolerant reader, ask how often the case really occurs; if only hand-crafted input reaches it, refuse it with a clear
error and document the refusal.

Source code carries no comments. Do not add any, including the explanatory comments a generated change tends to
carry: names, types and tests carry the meaning, and the documentation carries what code cannot show. The exceptions
are tool and compiler directives, doc comments on the public API of published packages, and licence headers of
vendored files.

When review finds a serious defect, fix its cause and every other place that relies on the same assumption, not only
the line that showed it. When a plan disagrees with the code, the code wins. Never claim a build or a test passed
without its output; if you could not run something, say so.

## Tests

A test proves behaviour, never a value: assert what the code does, not that a constant holds its literal or that a
file contains a line. Never write a test that reads source or project files and matches a pattern. No fixed sleeps and
no wall-clock assertions; use fake time or an awaited signal. Tests use xUnit v3 and AwesomeAssertions; the suites are
listed in [CONTRIBUTING.md](CONTRIBUTING.md#testing).

## Documentation

Update the documentation a change affects in the same pull request. Describe the system as it is now, without
history. Use no internal hostnames, private addresses, home paths or credentials, in docs or anywhere else in a diff.
Do not commit plans, task lists, notes or scratch files.

## Pull requests

Open a pull request against `main` when the branch is finished and its tests pass. Use Conventional Commits and push
follow-up commits rather than force-pushing during review. Leave the Claude Code session link out of pull request
descriptions, comments and reviews, and end a description written by Claude with:

`🤖 Generated with [Claude Code](https://claude.com/claude-code)`
