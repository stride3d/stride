# Upgrade corpus

Old projects, each as a release of Stride made it, one per folder. `UpgradeCorpusTests` copies each folder to `upgrade-corpus-out/<folder>/project` at the root of the checkout and checks that:

- `upgrade` of the asset compiler exits with 0 and leaves nothing to do by hand (no `upgrade-report.md`);
- each project records the upgrade to this engine, with nothing unfinished, and references the `Stride.*` packages of this engine;
- each project targets `net10.0`, and each executable keeps the platforms it had (`-windows`, `-android`, `-ios`) and gets no other, except `-windows` for a `win-*` runtime or none (the targets of 4.1 to 4.4 build such an executable for Windows);
- the executables of the platform that runs the test build;
- a second upgrade changes no file.

The logs and the reports of both upgrades stay in `upgrade-corpus-out/<folder>`. The copy is deleted when the test passes, unless `STRIDE_TESTS_KEEP=1`.

`NewGameTemplateIsUpToDate` checks the New Game template (`samples/NewGame`) the same way: `build/upgrade-newgame.cs --check` upgrades its HDR and LDR assets and fails when that changes one of them. `dotnet msbuild build/samples.proj -t:UpgradeNewGame` writes them. Its log is in `upgrade-corpus-out/NewGame-template`.

## Run

```
dotnet test tests/enduser/Stride.Samples.Tests/Stride.Samples.Tests.csproj --filter "FullyQualifiedName~UpgradeCorpusTests"
```

- The upgrade restores the release of each folder from nuget.org.
- A folder with Android or iOS projects needs the `android` and `ios` workloads: the code upgrade restores and loads these projects at their old framework. Without them, the upgrade stops and the test says which workload is missing.
- CI runs the test in the API-neutral leg of [test-enduser.yml](../../../../.github/workflows/test-enduser.yml), "Samples (Windows, API-neutral)".

## Add a folder

1. Make the project with the release itself (its Game Studio, or its templates), in a clean environment: its own `APPDATA` and `NUGET_PACKAGES`, every package from nuget.org.
2. Copy it here without its build output (`bin`, `obj`, `Bin`), and change none of its files. The project's own `.gitignore` can hide some of them, such as `*.manifest`: add these with `git add -f`.
3. Add a `README.md` that says the release, how the project was made, when, and what is unusual about it.
