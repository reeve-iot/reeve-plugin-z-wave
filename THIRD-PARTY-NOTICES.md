# Third-party notices

The Reeve Z-Wave integration is under the MIT licence in [LICENSE](LICENSE).

Each release artefact carries the notices of the third-party works it redistributes:

| Artefact | Notices |
|---|---|
| Adapter image | `/app/THIRD-PARTY-NOTICES.md` lists the NuGet packages in the adapter, each with its version and licence, and every licence or notice text they carry. `/opt/zwave-js-server/THIRD-PARTY-NOTICES.md` does the same for the npm packages of the bundled `zwave-js-server`. `/usr/local/LICENSE` is the licence of the Node.js runtime at `/usr/local/bin/node`, with the licences of the libraries built into it, and `/usr/local/share/licenses/node-bundled/` holds the texts of `libffi`, `nbytes` and `ncrypto`, which Node.js builds in and its `LICENSE` does not carry. `/usr/share/doc/reeve/OS-PACKAGES.md` lists every operating system package in the image, base image included, with its binary and source versions, the licence it declares, a written offer for the source code and the licence texts. The image also carries this project's licence at `/usr/share/licenses/reeve/LICENSE` and the label `org.opencontainers.image.licenses="MIT"`. |
| Plugin OCI artefact | None. Its layer holds only this project's assemblies; everything else it uses is provided by the Reeve host. |

The NuGet notices are written during `dotnet publish` by
[tools/third-party-notices/ThirdPartyNotices.targets](tools/third-party-notices/ThirdPartyNotices.targets), which the
adapter project enables with `<ReeveThirdPartyNotices>publish</ReeveThirdPartyNotices>`. Reeve's own packages
(`Reeve.*`) are not listed. The build fails when a shipped package carries no licence text and states no licence the
generator has a text for, or states a licence that requires a copyright notice (MIT, BSD-2-Clause, BSD-3-Clause, ISC)
and gives no copyright. Such a package gets its licence or copyright declared by hand as a
`ReeveThirdPartyPackageLicence` item in the targets file, with the licence text of its upstream release in
[tools/third-party-notices/licenses](tools/third-party-notices/licenses).

The npm notices are written by [tools/third-party-notices/npm-notices.mjs](tools/third-party-notices/npm-notices.mjs),
which the image build runs over every package installed under `/opt/zwave-js-server/node_modules`. It fails under the
same conditions, and a package is declared by hand in `SUPPLEMENTS` in that file. An npm package under an AND licence
expression needs a text for every licence in it. The generator's refusals are tested by
[tools/third-party-notices/notices.test.mjs](tools/third-party-notices/notices.test.mjs), which the image build runs
before it generates anything.

The image build also fails when `node -p "Object.keys(process.versions)"` names a component built into Node.js that
neither a section of `/usr/local/LICENSE` nor a `<component>.txt` in
[tools/third-party-notices/node-bundled](tools/third-party-notices/node-bundled) covers. A component that needs no
notice, such as the public domain `sqlite` or a version-only key, is listed in
[tools/third-party-notices/node-licences.mjs](tools/third-party-notices/node-licences.mjs).

The operating system notices are written by
[tools/third-party-notices/os-packages.sh](tools/third-party-notices/os-packages.sh), which the image build runs right
after `apk add`, the last step that changes packages, over the whole installed set. The build fails when the package
database cannot be read or a package declares a licence id with no text.

Alpine packages carry no licence text, so the repository supplies it.
[tools/third-party-notices/alpine-licenses](tools/third-party-notices/alpine-licenses) holds one `<SPDX-id>.txt` for
every licence id the installed packages declare, and
[tools/third-party-notices/alpine-packages](tools/third-party-notices/alpine-packages) holds, for the few packages
whose notice carries its own copyright line, the upstream notice. A directory there that names a package which is not
installed fails the build.

Several of the operating system packages are under the GPL or LGPL, among them `busybox`, `apk-tools` and the GCC
runtime libraries `libatomic`, `libstdc++` and `libgcc`. They are separate programs and libraries that run alongside
the adapter, are not linked into this project's code, and ship unmodified. The written offer in the image is the Reeve
project's: for at least three years after the last distribution of an image version, it provides the corresponding
source of those packages at the exact versions listed, on request through the issue tracker named in the offer. The
distribution's source pages are listed for convenience.
[tools/third-party-notices/test-os-packages.sh](tools/third-party-notices/test-os-packages.sh) tests the script and
runs in CI.
