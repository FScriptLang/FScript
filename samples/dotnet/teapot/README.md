# Utah teapot with direct .NET imports

Run a spinning copper teapot from FScript. The script creates the window, builds the mesh, compiles the shaders and draws each frame. It needs no provider project or separate build.

## Run from the repository root

```sh
fscript --permissions Native samples/dotnet/teapot/main.fss
```

The CLI restores [Raylib-cs](https://www.nuget.org/packages/Raylib-cs/7.0.2) on the first run. Grant `Native` only to scripts and dependencies you trust. Use a desktop with an OpenGL 3.3 driver. Resize the window, press Escape or close it to exit.

## Check the result

```sh
fscript --permissions Native samples/dotnet/teapot/main.fss -- --frames 3
fscript --permissions Native samples/dotnet/teapot/main.fss -- --headless
```

The first command opens the window for three frames and checks for copper at the center of the last frame. The second runs without a display. It checks mesh counts and verifies that the normals stay unit length through three rotations using `System.Numerics`. It skips OpenGL and shader compilation. You can supply a positive count after `--headless`. A failed check exits with status 1 and invalid arguments exit with status 2.

## How it works

1. [fscript.toml](fscript.toml) selects the NuGet package in library mode. Its package ID is `Raylib-cs` and its CLR namespace is `Raylib_cs`.
2. [teapot.fss](teapot.fss) defines the records that the [FFI sample](../../ffi/README.md) receives from its provider. It evaluates 32 Bézier patches to generate 2,592 vertices and 4,096 triangles. See the [model credits](THIRD-PARTY-NOTICES.md).
3. [main.fss](main.fss) expands the indices once. Each frame it passes normals and positions to Raylib's batching API through `R.Rlgl.Normal3f` and `R.Rlgl.Vertex3f`. The [shaders](lighting.fss) compute the copper finish and highlights. The script unloads its shader and closes the window on normal exit.

The original renderer uploads a mesh once through native pointers. Raylib's raw vertex buffer upload also requires a pointer, which direct imports cannot supply. This version makes two imported calls per triangle corner per frame. Compile for smoother animation.

## Compile for .NET

```sh
fscript compile samples/dotnet/teapot/main.fss --target dotnet --output out/teapot
dotnet out/teapot/main.dll --headless
```

The interpreter stages the native library automatically. For a compiled **graphical** run, copy the matching Raylib binary beside `main.dll`. The compiler already includes `Raylib-cs.dll`. For example, on Apple silicon with the default package cache, run

```sh
cp samples/dotnet/teapot/.fscript/packages/raylib-cs/7.0.2/runtimes/osx-arm64/native/libraylib.dylib out/teapot/
dotnet out/teapot/main.dll --frames 60
```

For another platform, select the corresponding file from the same package's `runtimes` directory.

| Runtime | Native file |
| --- | --- |
| `osx-arm64`, `osx-x64` | `native/libraylib.dylib` |
| `linux-x64` | `native/libraylib.so` |
| `win-x64`, `win-x86` | `native/raylib.dll` |
