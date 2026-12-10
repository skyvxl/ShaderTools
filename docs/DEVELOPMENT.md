# Development

## Requirements

- Windows x64; Visual Studio 2022 17.14+ or Visual Studio 2026.
- **Visual Studio extension development**, MSBuild and the **.NET Framework 4.7.2 targeting pack**. Add missing components through Visual Studio Installer.
- **.NET SDK 10** and **Node.js 20+** for the full build and tests.
- **clang-format** for the formatting test; that check is skipped if it is missing.
- NuGet access for restore. Recovering missing or modified server binaries requires the official GitHub release archive.

Regular Windows PowerShell 5.1 and Developer PowerShell both work. The script finds MSBuild and sets the matching VS targets version.

## Build

Open PowerShell in the **repository root**, containing `Shader Tools for Visual Studio.sln`, `README.md` and `scripts`. Check it first:

```powershell
Get-Location
Test-Path .\scripts\build.ps1
```

The second command must print `True`. Otherwise, use `Set-Location` to enter your checkout directory. Quote paths containing spaces. The `ShaderTools.VisualStudio` subfolder is not the root.

Build and run the tests:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build.ps1
```

The script verifies the server files, restores NuGet packages, builds the Release VSIX and runs unit and package tests. The execution-policy option applies only to this process.

Output: `ShaderTools.VisualStudio/bin/Release/ShaderTools.VisualStudio.vsix`.

For a build without tests:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build.ps1 -SkipTests
```

Use the script instead of `dotnet build` or a bare MSBuild command: it supplies the VSIX-specific build options. It does not install the extension.

## Run checks separately

After building, run these from the repository root:

```powershell
dotnet test .\ShaderTools.Tests\ShaderTools.Tests.csproj -c Release
node .\tests\lsp-smoke.mjs
node .\tests\backend-regression.mjs
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\test-package.ps1
```

The Node tests use the local server and bridge. The package test extracts the VSIX and checks its contents and server behavior, including include navigation, diagnostics, variants, formatting and shutdown.

The build workflow has been checked with Windows PowerShell 5.1 and VS 2022 Developer PowerShell, including a source copy without `bin` or `obj`. NuGet packages and the toolchain were already installed. Tests cover individual argument edits, unfinished and nested calls, stable hint identities, signature changes and completion signatures from the actual server, alongside the other editor and protocol checks.

## Troubleshooting

| Error | What to check |
| --- | --- |
| Script not found | Check the working directory with the commands above. |
| Script execution disabled | Use the full `powershell.exe` command above. Managed policies may require your administrator's help. |
| Hundreds of missing `Microsoft.VisualStudio` / `Newtonsoft` types | Update `build.ps1`. Older copies mixed VS 2022 shell settings with VS 2026 MSBuild and skipped NuGet reference imports. |
| MSBuild, VSSDK or reference assemblies missing | Use the build script and check the VS workload and targeting pack. |
| SDK or Node.js missing | Check the versions listed above and reopen the terminal after installation. |
| DLL or VSIX locked | Close VS instances using this development build and retry. |

For restore/download failures, check the first error and your package sources or network connection. Include the command, working directory and first error when reporting a build problem.

## Layout

- `ShaderTools.VisualStudio`: VS integration and editor features; .NET Framework 4.7.2.
- `ShaderTools.Core`: configuration, variants, protocol and classification; .NET Standard 2.0.
- `ShaderTools.Bridge`: server process and connection; .NET Framework 4.7.2.
- `ShaderTools.Tests`: .NET 10 unit tests, run separately from the VS solution.
- `tests/lsp-smoke.mjs`: tests against the actual server.

## Check in VS

Open the solution, set `ShaderTools.VisualStudio` as the startup project and press **F5** to use the experimental `Exp` instance. Close it before redeploying. For a Release installation, close VS and open the generated VSIX.

Use `examples/BasicShaders` and `examples/Coloring` to check completion, navigation, diagnostics while typing, variants, settings reload, colors, folding and hints. Also test theme changes, Save As, multiple views and workspace changes.

Also open the parent `examples` folder. Both `BasicShaders/shaders/triangle.frag` and `triangle.ps.hlsl` should resolve `colors.glsl` / `colors.hlsli` through `BasicShaders/.shadertools.json`. Inspect the active shader in **Shader Explorer > Includes** and check that `configurationPath` points to that nested file and `includes` contains `BasicShaders/include`. Saving a nested configuration should update open shaders without restarting the server. These checks apply to Shader Tools' HLSL support; a separate HLSL editor has its own configuration.

For the navigation bar, open `triangle.vert`, switch to an HLSL tab, then open `triangle.frag`. The shader bar should list `colors.glsl`, `vertexColor`, `outputColor` and `main`; selecting `main` should move the caret to its declaration. This switch-and-select sequence was checked in a separate VS 2022 profile for 0.2.8. The integration replaces VS's known default LSP dropdown only on Shader Tools content types, and leaves other language providers alone. If VS changes that internal provider type, the ownership check may need updating.

For argument hints, declare `float example(float first, int second);` and type `example(3.3, 2` in a function body. `first:` should appear when you enter `3`, and `second:` when you enter `2`, without waiting for `)`. Deleting `2` should remove only `second:`. This sequence, an empty argument with a closing parenthesis, and parameter renames at both call sites were checked in a separate VS 2022 test profile for 0.2.4. Unit tests also cover nested and multiline calls. Repeat these checks when changing hint handling.

For navigation, declare `float shade(float scalar)` and `float shade(vec2 coords)` in a fragment shader. Press F12 on `shade(uv)` where `uv` is a `vec2`. If the server returns both declarations, use the arrow keys and Enter to choose one. Check that F12 on a quoted include opens its file directly. Both F12 cases were verified in isolated VS 2022 and VS 2026 profiles for 0.3.0. Repeat with Ctrl+click to test the mouse gesture separately.

For conditional branches, open the parent `examples` folder and follow the [BasicShaders walkthrough](../examples/BasicShaders/README.md). Right-click the start of each directive and compare the suggestions with those from the dimmed assignment below it. Check that the dimmed lines and parameter hints follow the active branch. Move the caret to another line after inspection and verify that activation asks for a fresh inspection. Check that **Restore previous** also works after refreshing the variant list. The source file and existing variant catalog should remain unchanged.

HLSL may use the separate HLSL Tools editor. See the BasicShaders README for its configuration.

## Project-scoped analysis

Visual Studio connects to one bridge. The bridge starts a shader-language-server process for each active project configuration and supplies the merged settings at startup. Documents that resolve to the same configuration share a process. Two projects can therefore include the same header with different defines or include paths. A configuration change reloads the affected project and reopens its current document buffers.

The bridge routes document requests to their owning process, combines symbol search results across active projects and uses the selected variant's dependency tree to track its headers. When troubleshooting, use **Extensions > Shader Tools > Show server output** to check which project handled the shader and **Shader Explorer > Includes** to see the effective configuration and include paths.

## Bundled server

The VSIX includes the three native files from the [shader-language-server v2.1.0 Windows x64 release](https://github.com/antaalt/shader-sense/releases/tag/v2.1.0). The build verifies each checked-in file against the SHA-256 pins in `scripts/server-release.psd1` and checks the server's reported version. If a file is missing or has changed, `scripts/acquire-server.ps1` downloads the release ZIP, verifies its digest and contents, then installs the verified files.

The bridge reads `serverInfo.version` during LSP initialization. For 2.x it translates variant and dependency tree fields between the editor's `url` and the server's `uri`. The custom server setting also supports 1.6.2. Existing variant files need no changes. To check either server, pass `--server <path-to-exe>` to both Node test commands above.

To restore the bundled server from a local archive, run the following command.

```powershell
.\scripts\acquire-server.ps1 -ArchivePath .\shader-language-server-x86_64-pc-windows-msvc.zip
```

When updating, check the Windows x64 ZIP against the release's published digest, update the release pins, restore the native files and refresh the [dependency notices](../THIRD-PARTY-NOTICES.md). The package test checks the hashes again inside the finished VSIX and runs the bridge smoke and regression tests with that copy.
