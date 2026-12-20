# Shader Tools for Visual Studio

Shader Tools is a Visual Studio extension for editing GLSL and HLSL shaders. WGSL support covers syntax highlighting and Naga diagnostics.

## What it does

- Highlights shader code and shows compiler errors as you type.
- Provides IntelliSense, function signatures and inline parameter hints.
- Jumps to symbol definitions and opens files referenced by `#include`.
- Lists functions and types in the navigation bar.
- Shows the include tree and lets you search symbols in Shader Explorer.
- Dims inactive branches and lets you try shader variants without changing project files.
- Checks GLSL programs assembled from several files and maps errors back to the source.
- Formats shaders with clang-format on demand or on save.

## Install

Requires **Visual Studio 2022 17.14+ or Visual Studio 2026 on Windows x64**.

Install from the [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=skyvxl.shader-tools-for-visual-studio) or download `ShaderTools.VisualStudio.vsix` from [GitHub Releases](https://github.com/skyvxl/ShaderTools/releases). Close Visual Studio before running the VSIX.

The extension bundles [shader-sense](https://github.com/antaalt/shader-sense) and DXC. Formatting requires `clang-format.exe`. If you have the older **GLSL language integration** extension, disable it to avoid editor conflicts.

## Editor

Open [BasicShaders](examples/BasicShaders) as a folder. In `shaders/triangle.frag`, press **F12** on `colors.glsl` to open the header or on `exampleTint` to jump to its definition.

| Action | Default shortcut |
| --- | --- |
| Completion | `Ctrl+Space` |
| Signature help | `Ctrl+Shift+Space` |
| Go to definition | `F12` or `Ctrl+click` |
| Format document | `Ctrl+K, Ctrl+D` |

**Extensions > Shader Tools > Shader Explorer** lets you search symbols and manage variants. Under **Includes**, choose **Inspect active shader** to see the files the compiler used, the active defines and the compilation settings. Double-click an include to open it.

## Project settings

**Extensions > Shader Tools > Project settings** opens the active shader's `.shadertools.json`. Set include paths and defines here. Shader Tools does not import them from `.vcxproj`, CMake or engine builds.

This example validates GLSL without SPIR-V restrictions.

```json
{
  "includes": ["shaders/include"],
  "defines": { "USE_SHADOWS": "1" },
  "glsl": { "targetClient": "None", "spirvVersion": "None" }
}
```

- Settings load from the solution or folder root down to the shader's directory. Standalone files use the nearest parent configuration.
- Nested settings override parent values. Objects such as `defines` merge by key. Arrays such as `includes` replace the parent array.
- Relative paths start at the settings file's directory. `${workspaceFolder}` refers to the open solution or folder.
- Settings reload on save. Invalid files leave the last valid settings in effect. Check **Extensions > Shader Tools > Show server output** for errors.

### GLSL and HLSL

See the [Vulkan and HLSL example](examples/BasicShaders/.shadertools.json) and the [settings schema](schemas/shadertools.schema.json) for supported targets, profiles and shader models.

GLSL uses the shader's `#version` by default. To override it, set `glsl.version` to `{ "version": 450, "profile": "Core" }`. Both `autoMapBindings` and `autoMapLocations` default to `false`. For Vulkan, prefer explicit locations because automatic assignment can still produce invalid SPIR-V.

If your engine prepends a header, set `glsl.preamble` or `hlsl.preamble` to its path. For GLSL, put `#version` first in the preamble and omit it from the shader. Save the header to refresh affected shaders. An empty path clears an inherited preamble.

## Shader variants

**Extensions > Shader Tools > Edit shader variants** opens the nearest [`.shader-variants.json`](examples/BasicShaders/.shader-variants.json). Each entry specifies a shader, entry point, stage, defines and include paths. Paths are relative to the catalog. For HLSL pixel shaders, use the `fragment` stage.

In **Shader Explorer > Variants**, choose **Refresh** after editing the catalog, **Activate** to select a variant or **Automatic** to clear it. **Load…** also accepts shader-validator databases.

If you load a catalog with a name other than `.shader-variants.json`, `file` and `includes` resolve from the workspace root. Paths inside `sources` always resolve from the catalog folder.

### GLSL programs built from several files

Try [SharedLighting](examples/SharedLighting) to see two active programs use the same file with different defines.

If your engine joins files before compiling, list them in order in `.shader-variants.json`. This example supplies the version, skips the first line of `lighting.frag` and appends the implementation after `main`.

```json
[
  {
    "name": "Lighting",
    "file": "lighting.frag",
    "entryPoint": "main",
    "sources": [
      { "text": "#version 460 core" },
      "common.glsl",
      { "file": "lighting.frag", "fromLine": 2 },
      "lighting.glsl"
    ]
  }
]
```

Each part starts on a new line. `fromLine` and `toLine` count from 1 and include both ends. For a plain `.glsl` file, set `stage` explicitly.

Line ranges follow edits while the file is open. If you save changes that move a range, update the catalog before reopening the file.

In **Shader Explorer > Variants**, double-click a program or choose **Activate**. Diagnostics, completions, hover and Go to Definition use the assembled shader. You can keep up to eight programs active. Choosing another variant of the same entry file replaces only that variant.

Each entry file uses its own defines. A shared source uses the most recently activated program that contains it. Activate a program again to give it priority. **Deactivate** stops the selected program. **Automatic** clears all programs. Selecting a variant without `sources` also ends multi-program editing.

Files reached only through `#include` keep their own editor context when opened separately. **Check program** still checks those headers with the program's defines.

If a program uses the same lines more than once, select a copy under **Repeated sources** and click **Activate**. Part numbers start at 1 and include generated text. To set a default in the catalog, use `{ "file": "common.glsl", "preferred": true }` for one copy. The compiler still checks every copy.

**Check program** runs a single check without changing the active program. Double-click a diagnostic to open its source. Both modes use unsaved edits in open shader buffers. Save changes to files that Visual Studio opens as plain text before checking.

If several `#line` directives assign the same number, **Check program** can list several locations under one error. Double-click a location to open it.

### Try an inactive branch

1. Right-click a GLSL or HLSL directive such as `#if`, `#ifdef` or `#elif`, or a dimmed line inside the block. Choose **Inspect branch at caret**.
2. Review the suggested defines in **Branch**. Choose **Activate saved variant** or **Try temporary variant**.
3. Use **Restore previous** to switch back. **Save as…** exports a temporary variant to a new JSON file unless it uses environment variables.

For a shared header, first activate a variant of the shader that includes it. Project and stage defines override variant values. The server may have no suggestions for `#else` or conditions that require undefining a macro.

## Editor options

Open **Tools > Options > Shader Tools > General**. Project settings override global options.

- **Format on save** uses your project's `.clang-format` by default. If `clang-format.exe` is missing from Visual Studio and `PATH`, set **clang-format directory** and choose **Extensions > Shader Tools > Restart language server**.
- **Use C++ colors for shaders** uses Visual Assist colors when available, otherwise the C++ theme colors. Turn it off for TextMate highlighting.
- **Enable Visual Assist in shaders** enables basic VA features in GLSL and HLSL. It also allows VA in other secondary file types. After changing it, close all windows of that Visual Studio version and reopen your project.
- Turn off **Enable HLSL** to use the separate HLSL Tools editor. It reads [`shadertoolsconfig.json`](examples/BasicShaders/shadertoolsconfig.json). Reopen HLSL tabs after switching editors or editing that file.

[Build and debug](docs/DEVELOPMENT.md) · [Third-party notices](THIRD-PARTY-NOTICES.md)
