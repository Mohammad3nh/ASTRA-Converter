# ASTRA Converter

**GTA V vehicle add-ons → Mafia II Classic** · Windows x64 · C# / WPF · C++ · Lua

ASTRA helps modders bring a vehicle into Mafia II Classic without manually rebuilding each mesh, material and wheel. Drop a supported vehicle pack into the desktop app to start conversion and installation. The Arabic and English interface shows the detected vehicle, a 3D preview and progress through 20 stages.

![ASTRA Converter desktop window with a vehicle drop area, preview pane and installed cars](preview.png)

> **Experimental source release.** Use a separate, backed-up installation of Mafia II Classic for testing. Conversion writes game archives, tables, materials and a version-specific runtime. Close the game first and back up your saves and any existing mods, including other DirectInput loaders.

## What works with ASTRA

| Area | Scope |
| --- | --- |
| Input | An **OPEN RPF7** vehicle pack, a folder containing an RPF, or a ZIP/OIV containing an RPF. Extract RAR and 7z archives first. Encrypted packs are rejected. |
| Vehicle | Reads YFT geometry, YTD textures and available metadata. Maps the body, rig, wheel positions, materials and handling to a Classic donor vehicle. |
| Preview | A WPF viewport displays the detected model. The BC7 reader uses the Direct3D 11 WARP software renderer. |
| Installation | Builds and verifies SDS data, registers the vehicle, and tracks installed cars for removal and backup restoration. |
| Compatibility | Targets Mafia II **Classic** on Windows. The in-game component targets a specific 32-bit Classic build. Other executable versions, loaders and vehicle layouts can behave differently. Definitive Edition is unsupported. |

## Build on Windows

Use a 64-bit PowerShell session with the .NET 11 SDK, the .NET 11 Desktop Runtime, Visual Studio C++ Build Tools (x86 and x64) and the Windows SDK. Place these dependencies directly in the indicated directories. They are not bundled.

| Directory | Required files |
| --- | --- |
| `deps/illusion/` | From [Illusion Toolkit](https://github.com/mafia2online/illusion-toolkit/releases) 0.5.2 for Windows x64 — `Illusion.Assets.dll`, `Illusion.Bridge.dll`, `Illusion.Domain.dll`, `Illusion.Formats.dll` and native `Mafia.Formats.dll`. |
| `deps/codewalker/` | [CodeWalker.Core 1.0.3](https://www.nuget.org/packages/CodeWalker.Core/1.0.3), [SharpDX 4.2.0](https://www.nuget.org/packages/SharpDX/4.2.0) and [SharpDX.Mathematics 4.2.0](https://www.nuget.org/packages/SharpDX.Mathematics/4.2.0). Copy the three compatible .NET Standard DLLs from the packages. |

From the repository root, run the following commands.

```powershell
pwsh -NoProfile -File .\Build-Converter.ps1
.\ASTRA-Converter.exe
```

The launcher starts the app under `app/`. Pass `-ToolkitDir` and `-CodeWalkerDir` to use existing dependency folders. If the compiler is elsewhere, set `-VcBuildDir` to the directory containing `vcvars32.bat` and `vcvars64.bat`.

For a compile check without packaging, use `pwsh -NoProfile -File .\Build-Converter.ps1 -CompileOnly` with the self-contained Windows x64 distribution of PowerShell 7.7 that includes Roslyn and WPF. This writes compiled components to `obj/`. The SDK publish step is separate.

## Check a build before installing a car

The following commands read game information or open a temporary preview. They do not install a vehicle.

```powershell
.\ASTRA-Converter.exe --cli detect-game --no-uac
.\ASTRA-Converter.exe --cli list --no-uac
.\ASTRA-Converter.exe --cli gui-smoke-test --preview-rpf "D:\Mods\Example\dlc.rpf" --screenshot "preview-test.png" --no-uac
```

Replace the example path with a vehicle pack you are allowed to use. Omit `--preview-rpf` and its value to test just the window. The normal drag-and-drop workflow starts installation automatically.

## Source guide

- [Program.cs](src/Program.cs) dispatches desktop and command-line operations.
- [Engine](src/Engine) handles archive parsing, geometry, materials, physics, SDS verification and backup transactions. Start with [ConversionPipeline.cs](src/Engine/ConversionPipeline.cs) to trace a conversion.
- [MainWindow.cs](src/Gui/MainWindow.cs) implements the interface and 3D viewport.
- [Runtime](src/Runtime) contains the launcher, BC7 decoder, Classic integration and Lua vehicle menu.

## Project status and rights

This snapshot has been checked locally for managed and native compilation, game detection, installed-car listing, GUI rendering and rejection of a malformed RPF. A clean SDK publish and a full in-game conversion have not been verified for this snapshot.

The source is available for inspection. No open-source license has been granted for ASTRA's original code at this time. Third-party libraries, games and vehicle assets remain subject to their respective terms. No game archives, vehicle packs, keys or compiled third-party libraries are included.

For a reproducible issue, include the Classic build, input format, last completed stage and a redacted error message. Please keep game files and private paths out of public reports.
