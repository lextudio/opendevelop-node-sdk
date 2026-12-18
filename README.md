# OpenDevelop.Node.Sdk

An MIT MSBuild SDK for Node projects (`.nodeproj`): a folder with a `package.json`, built with npm, pnpm, yarn or bun,
that sits in a `.sln`/`.slnx` next to .NET projects, for example a Vite client beside an ASP.NET Core server.
[OpenDevelop](https://github.com/lextudio/OpenDevelop) loads, builds, runs and debugs these projects.

## Why not `.esproj`

Visual Studio's JavaScript project type, the `.esproj`, needs `Microsoft.VisualStudio.JavaScript.Sdk`. That SDK is
closed source, and its licence (Visual Studio add-on terms) allows it to be used solely with Visual Studio or VS Code
and forbids redistributing it. OpenDevelop therefore neither ships it nor evaluates or runs it. The old Node.js Tools
`.njsproj` imports targets that exist only inside a Visual Studio installation, and Visual Studio itself converts it to
`.esproj` now. Neither is supported.

This SDK is an MIT project type of its own for anything built with Node tooling (npm, pnpm, yarn or bun): a
`package.json` folder holding JavaScript or TypeScript, front end (Vite, React, Angular, Vue) or back end (Express,
Nest). It sits in a `.sln`/`.slnx` next to .NET projects, for example as the client of an ASP.NET Core server.

Its extension is `.nodeproj`. The others were taken: `.esproj` (Microsoft's JavaScript SDK), `.njsproj` (Node.js
Tools), `.jsproj` (Windows Store JavaScript apps), `.tsproj` (Beckhoff TwinCAT 3).

## The project file

```xml
<Project Sdk="OpenDevelop.Node.Sdk">
  <PropertyGroup>
    <StartupCommand>npm run dev</StartupCommand>
    <BuildOutputFolder>dist</BuildOutputFolder>
  </PropertyGroup>
</Project>
```

Everything is optional; an empty `<Project Sdk="OpenDevelop.Node.Sdk" />` works off `package.json`. The property names
are the ones Microsoft documents publicly for `.esproj`, so an `.esproj` moves over by renaming it and changing its
`Sdk` attribute. Only the names are shared; the implementation is our own.

| Property | Default | Meaning |
|---|---|---|
| `NodePackageManager` | detected: `packageManager` field, then the lock file (`pnpm-lock.yaml`, `yarn.lock`, `bun.lockb`/`bun.lock`), else `npm` | The tool the commands below use |
| `ShouldRunNpmInstall` | `true` | Install packages before Build when `node_modules` is missing or older than `package.json` / the lock file |
| `NodeInstallCommand` | `<pm> install` (`npm ci` is not the default: it deletes `node_modules`) | The install command |
| `ShouldRunBuildScript` | `true` | Run `BuildCommand` on Build |
| `BuildCommand` | `<pm> run build`, else `<pm> run compile`, when `package.json` has that script; else nothing | The build |
| `CleanCommand` | `<pm> run clean` when the script exists | Run by Clean, before the output folder is deleted |
| `TestCommand` | `<pm> run test` / `<pm> test` when the script exists | Run by the `Test` target (`dotnet msbuild -t:Test`) |
| `StartupCommand` | `<pm> run start`, else `dev`, else `server`, when the script exists | What F5 starts |
| `PublishCommand` | `BuildCommand` | Run by Publish |
| `BuildOutputFolder` | `dist` | The bundler's output: excluded from the items, deleted by Clean, copied by Publish |
| `NodeToolsPath` | empty | A folder put first on `PATH` for every command (OpenDevelop sets it to the Node it finds) |
| `EnableDefaultNodeItems` | `true` | The default item glob below |

`DefaultProjectTypeGuid` is `{3DE54B07-0B80-49DB-AA9F-D3A7E376647A}`, so `dotnet sln add` can add the project to a `.sln`
or `.slnx`. OpenDevelop's project binding uses the same GUID.

## The SDK

`src/OpenDevelop.Node.Sdk/Sdk/`, two files and no assembly:

- `Sdk/Sdk.props` and `Sdk/Sdk.targets`: the defaults above and the items. Every file under the project folder is a `None` item except
  `node_modules/**`, `$(BuildOutputFolder)/**`, `bin/**`, `obj/**` and dot folders (`.git`, `.vs`, `.vscode` stays in).
  MSBuild does not walk an excluded folder given this way, so a large `node_modules` costs nothing.
- `Sdk/Sdk.targets`: its own small set of targets. It does **not** import `Microsoft.Common.targets`: those would make
  NuGet restore treat the project as a .NET project without a target framework. It defines only what a build, a
  solution and a referencing `.csproj` call:
  - `Restore` (no-op). A solution restore asks every project `_IsProjectRestoreSupported` and warns (NU1503) about one
    without it, then asks the supported ones for `_GenerateRestoreGraphProjectEntry`: the project answers that it is
    supported and has no entry, so `dotnet restore` of a solution stays quiet,
  - `Build` = `NodeInstall` (incremental: inputs `package.json` and the lock file, output a stamp in `obj/`) then
    `NodeBuild` (incremental: inputs the `None` items, output a stamp, so an unchanged project does not re-bundle),
  - `Clean`, `Rebuild`, `Publish` (copies `$(BuildOutputFolder)` to `$(PublishDir)`), `Test`,
  - the ProjectReference protocol a `.csproj` with `<ProjectReference ... ReferenceOutputAssembly="false" />` calls:
    `GetTargetFrameworks` (no frameworks, like a legacy project), `GetTargetPath` (none), `GetNativeManifest`,
    `GetCopyToOutputDirectoryItems` and `GetCopyToPublishDirectoryItems` (none yet).
  There is no `dotnet run` support: it insists on a runnable .NET target framework, and faking one would make tools
  treat the project as .NET. F5 in the IDE and `npm run dev` in a terminal start it.
  Commands run through `Exec` (`/bin/sh` or `cmd`), in the project folder, with `NodeToolsPath` first on `PATH`. When
  the package manager or Node cannot be found the build fails with one clear error naming what is missing and
  `NodeToolsPath`, not with a shell's "command not found".
- `package.json` is read with property functions (`File.ReadAllText` and a strict pattern over the `scripts` object,
  whose values are always strings): MSBuild cannot parse JSON, and a task assembly or an inline task would cost more
  than that. The package manager comes from the `packageManager` field, then the lock files.
- `DefaultTargets="Build"`: without it MSBuild would run the first target in the file.

- A solution file names a `.nodeproj` by its type: `dotnet sln add` writes `Type="3de54b07-0b80-49db-aa9f-d3a7e376647a"`
  into an `.slnx`, without which MSBuild's solution parser fails with "ProjectType '' not found".

## Status

Published to lextudio's GitHub Packages only, not to nuget.org. `.github/workflows/publish.yml` tests and packs every
change under `src/` or `tests/` pushed to `master` (and on request) as `OpenDevelop.Node.Sdk`
`0.1.0-preview.<run>.<attempt>`; pull requests are tested and packed but not published. OpenDevelop restores a
pinned version (`OpenDevelopNodeSdkVersion` in its `Directory.Packages.props`), ships it in its TypeScript add-in and
resolves `Sdk="OpenDevelop.Node.Sdk"` itself, so a `.nodeproj` builds inside OpenDevelop. A command-line build can use
the package through a feed that has it: `Sdk="OpenDevelop.Node.Sdk/<version>"`, or the version in `global.json`
`msbuild-sdks`.

## Tests

```bash
dotnet test --project tests/OpenDevelop.Node.Sdk.Tests -c Debug
```

They build sample projects with the real dotnet/MSBuild and a fake package manager on `NodeToolsPath`: no network and
no Node needed. Covered: install and build order and incrementality, `ShouldRun*` switches, Clean (and that it never
deletes outside the project), the missing-tool error, default commands and package-manager detection from
`package.json` and lock files, the item exclusions, and a `.csproj` referencing the `.nodeproj` through a quiet
solution restore and build.

## License

MIT, see [LICENSE](LICENSE).
