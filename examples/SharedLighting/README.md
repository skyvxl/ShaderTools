# Shared lighting

1. Open this folder in Visual Studio and open `day.frag`.
2. In **Extensions > Shader Tools > Shader Explorer > Variants**, double-click **Day**, then **Night**. Both programs stay active.
3. Press **F12** on `lightSurface` in either fragment shader. In `lighting.glsl`, the night branch is active because **Night** was selected last.
4. Double-click **Day** again. The active branch switches to daylight. Each fragment shader keeps its own value of `NIGHT`.

To try live diagnostics, change `albedo` to `missingColor` in the night branch without saving. Select **Night** and click **Check program**. Double-click the error to open the line in `lighting.glsl`. **Day** should still pass. Undo the edit.

The first three lines of each fragment shader let it compile on its own with include support. The [program catalog](.shader-variants.json) replaces those lines with a version directive and the shared source, just as an engine might do before compilation.
