# Dependencies

The libraries that Stride uses but doesn't build with the engine. A few folders hold third-party SDKs as they are
released. The others are built by the `Dep: ...` workflows, which you start by hand:

- The third-party libraries are built in [stride3d/stride-deps](https://github.com/stride3d/stride-deps), which has
  their build files, their patches and their workflows. Its README explains how their versions are numbered and how to
  debug with their debug files.
- The wrappers of Stride (`sources/tools/Stride.TextureConverter.Wrappers/DxtWrapper`,
  `sources/tools/Stride.Assets.Wrappers/MsdfgenWrapper` and `VhacdWrapper`) are built here, by `dep-dxtwrapper.yml`,
  `dep-msdfgen.yml` and `dep-vhacd.yml`. They use the scripts of stride3d/stride-deps, and keep their debug files there
  too.

## Two kinds of dependencies

- **Packages**: `Stride.Dependencies.*` packages, built, signed and published to nuget.org by stride3d/stride-deps.
  `sources/Directory.Packages.props` pins the version that Stride uses.
- **Committed binaries**: the folders here hold the libraries themselves, in Git LFS. To update one, run its
  workflow, copy the files of its artifact here, and commit them. The `VERSION.txt` (or `README.md`) of the folder
  names the version, the source, its commit, the run that built it and its debug files.

Don't commit debug files here: this folder is in Git LFS, and every clone downloads all of it.

## Testing a package before it is published

A pull request can test a package in all of CI before a maintainer approves its publish: it pins the version in
`sources/Directory.Packages.props` and lists the URL of the run that built it, one per line, in
`deps/unpublished-packages.txt` (a bare run id is a run of stride3d/stride-deps). Each job then restores the package
from the artifacts of the run (`.github/actions/unpublished-packages`). Gate fails until the file is removed, once the
package is on nuget.org.
