LiveSPICE VST3 plugin
=====================

A cross-platform VST3 version of the LiveSPICE plugin. It runs the same simulation as the Windows plugin
(`LiveSPICEVst`, a VST3 plugin made with AudioPlugSharp, which only runs on Windows), and saves its state in the same
format.

It is made of two parts:

- `Native/`: the VST3 plugin itself, written in C++ with the [VST3 SDK](https://github.com/steinbergmedia/vst3sdk)
  (MIT license). The editor uses VSTGUI, which is part of the SDK. This part hosts the .NET runtime (with
  `hostfxr`/`nethost`, the documented way to host .NET in a native application), and forwards audio, parameters and
  state to the managed part.
- `Managed/`: a .NET 8 library with the plugin logic. It shares `SimulationProcessor` and the component wrappers with
  the Windows plugin, and exports a small C interface (`NativeExports.cs`) for the native part.

The simulation runs on the regular .NET runtime (JIT), not NativeAOT: LiveSPICE compiles each circuit to code at run
time (`System.Linq.Expressions`), which needs the JIT to run at full speed.

Status: tested on macOS (Apple Silicon) in REAPER. The CMake project also has the code paths for Windows and Linux,
but they haven't been built or tested yet.

This plugin was written by an AI (Anthropic's Claude, using Claude Code), directed and tested by a human
contributor. See [the main README](../README.md#about-the-cross-platform-port-and-performance-work) for what was
tested and what still needs testing.

Requirements
------------

- The .NET 8 runtime to run the plugin, and the .NET 8 SDK (and the .NET 6 SDK, for the solver helper) to build it.
- CMake 3.25 or newer, and a C++17 compiler (Xcode on macOS).
- The VST3 SDK:

```bash
git clone --recursive --branch v3.8.1_build_84 https://github.com/steinbergmedia/vst3sdk.git
```

Building
--------

```bash
cmake -S LiveSPICEVst3/Native -B build -DCMAKE_BUILD_TYPE=Release -DVST3_SDK_DIR=/path/to/vst3sdk
cmake --build build --config Release
```

This builds `build/VST3/Release/LiveSPICE.vst3`, and publishes the managed part into the bundle
(`Contents/Resources/managed`). On macOS, the bundle is signed ad hoc.

The SDK's validator can check the plugin:

```bash
cmake --build build --config Release --target validator
build/bin/Release/validator build/VST3/Release/LiveSPICE.vst3
```

On macOS, the plugin is built for the architecture of the build machine (`CMAKE_OSX_ARCHITECTURES`), because the
.NET host library is per architecture.

Installing
----------

Copy `LiveSPICE.vst3` to the VST3 folder (`~/Library/Audio/Plug-Ins/VST3` on macOS), and rescan plugins in the host.

Using the plugin
----------------

- **Load circuit...** loads a LiveSPICE schematic (`.schx`). The output is silent while the circuit is built, then
  fades in.
- The knobs and switches of the circuit are shown in the editor, and are host parameters (up to 16), so they can be
  automated.
- **Oversample**: the simulation runs at this multiple of the sample rate. Higher is more accurate and uses more CPU.
- **Iterations**: the maximum number of Newton iterations per sample. 32 is the default; lower values can stop before
  the circuit converges on loud signals.
- **Safety buffer**: Off by default (no added latency). When set, the simulation runs on a worker thread, ahead of
  the host's audio thread, with this much extra latency (plus one host block), which the plugin reports to the host.
  This keeps short stalls of the simulation from causing dropouts, at the cost of latency.

Events (loading circuits, state changes, errors) are logged to `~/Library/Logs/LiveSPICE.log` on macOS,
`%LOCALAPPDATA%\LiveSPICE\LiveSPICE.log` on Windows and `~/.cache/LiveSPICE.log` on Linux.

How it handles real time
------------------------

- The host's audio thread never compiles or solves anything: circuits are solved in a helper process
  (`LiveSPICE.SolverHost`) and compiled on a background thread, then swapped in atomically (see `docs/Performance.md`).
- Parameter changes from the audio thread are lock-free (they only set values and queue a rebuild).
- With the safety buffer, the host's audio thread doesn't run any managed code, it only copies samples to and from
  lock-free ring buffers, so garbage collection pauses can't stop it. On macOS, the worker thread joins an audio work
  interval, so the system runs it on a fast core.

Known limitations
-----------------

- Changing a knob rebuilds the circuit. This happens in the background (the old circuit keeps playing until the new
  one is ready), but finishing the rebuild can briefly pause the audio thread (a .NET garbage collection), which can
  be heard as a small click at very small buffer sizes. Making component values parameters of the compiled
  simulation, so knobs don't need a rebuild, would fix this.
- Only 16 circuit controls are exposed as host parameters.
- The macOS build is ad hoc signed, not notarized.
