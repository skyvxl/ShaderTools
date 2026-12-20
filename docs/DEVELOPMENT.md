# Development

## Requirements

- Windows x64 with Visual Studio 2022 17.14+ or Visual Studio 2026.
- **Visual Studio extension development** workload, MSBuild and the **.NET Framework 4.7.2 targeting pack**.
- .NET 10 SDK and Node.js 20+. The formatting test requires `clang-format` and is skipped if it is missing.

## Build

Run from the repository root in Windows PowerShell or Developer PowerShell.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build.ps1
```

The script verifies the bundled server, restores NuGet packages, builds the Release VSIX and runs the tests. Append `-SkipTests` to build only.

The package is written to `ShaderTools.VisualStudio/bin/Release/ShaderTools.VisualStudio.vsix`.

## Debug in Visual Studio

Open `Shader Tools for Visual Studio.sln`, set `ShaderTools.VisualStudio` as the startup project and press **F5**. Close the experimental instance (`Exp`) before redeploying.

Open [BasicShaders](../examples/BasicShaders) for includes and variants or [Coloring](../examples/Coloring) for highlighting. Use **Extensions > Shader Tools > Show server output** to inspect language server errors.

## Run tests separately

The unit test project is separate from the Visual Studio solution.

```powershell
dotnet test .\ShaderTools.Tests\ShaderTools.Tests.csproj -c Release
```

The package checks run both Node.js suites against the binaries inside the Release VSIX.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\test-package.ps1
```

Run either suite against the local Release build, optionally adding `--server <path-to-exe>` to select a different server.

```powershell
node .\tests\lsp-smoke.mjs
node .\tests\backend-regression.mjs
```

## Project layout

| Project | Responsibility |
| --- | --- |
| `ShaderTools.VisualStudio` | VSIX, editor integration and Shader Explorer |
| `ShaderTools.Core` | Configuration, variants, symbol classification and protocol adapters |
| `ShaderTools.Bridge` | Language server processes and request routing |

The bridge starts one server per active project configuration so projects can share a header with different defines. To see which settings apply, open **Shader Explorer > Includes > Inspect active shader**.

## Bundled server

The build checks the server version and SHA-256 hashes against [server-release.psd1](../scripts/server-release.psd1). If files are missing or modified, it downloads and verifies the pinned Windows x64 release. For an offline restore, use a local archive.

```powershell
.\scripts\acquire-server.ps1 -ArchivePath .\shader-language-server-x86_64-pc-windows-msvc.zip
```

When updating [shader-sense](https://github.com/antaalt/shader-sense/releases), update the release tag, archive hash and file hashes in `server-release.psd1`. Run the full build and include the updated files from `ShaderTools.VisualStudio/Server` and [third-party notices](../THIRD-PARTY-NOTICES.md) in the change.

## Build problems

- **Missing Visual Studio or Newtonsoft types** — use `build.ps1` so the MSBuild version matches the Visual Studio targets. Check the first NuGet restore error.
- **Missing VSSDK or reference assemblies** — check the workload and targeting pack in Visual Studio Installer.
- **Locked DLL or VSIX** — close the Visual Studio instance using the build and retry.
