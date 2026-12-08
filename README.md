About
-----

LiveSPICE is a circuit simulator that attempts to run in real time with minimal latency for audio signals.
It processes signals from audio input devices attached to your computer, and plays the results to the speakers.

For more information, see http://www.livespice.org.

Platforms
---------

| Project | Windows | macOS | Linux |
|---|---|---|---|
| LiveSPICE application (`LiveSPICE`) | Yes | No (WPF) | No (WPF) |
| Windows plugin (`LiveSPICEVst`, a VST3 plugin made with AudioPlugSharp) | Yes | No | No |
| Cross-platform VST3 plugin (`LiveSPICEVst3`) | Not built or tested yet | Yes (Apple Silicon, tested in REAPER) | Not built or tested yet |
| Simulation library (`Circuit`) and tests (`Tests`) | Yes | Yes | Yes |

The Windows-only projects can still be compiled on other platforms (with `-p:EnableWindowsTargeting=true`), to check
changes to the shared code.

Building
--------

The LiveSPICE solution requires the ComputerAlgebra project: https://github.com/dsharlet/ComputerAlgebra

To clone the LiveSPICE repo, run the following commands:

```bash
git clone --recursive https://github.com/dsharlet/LiveSPICE.git LiveSPICE
```

Building needs the .NET 6 and .NET 8 SDKs. To run the tests (on any platform):

```bash
cd Tests
dotnet run -c Release test "Circuits/*.schx"
dotnet run -c Release test "Examples/*.schx"
```

The VST3 plugin is built with CMake and the VST3 SDK, see [LiveSPICEVst3/README.md](LiveSPICEVst3/README.md).

Real-time performance
---------------------

Simulations are built in the background (the audio thread never compiles or solves a circuit), circuits are solved
in a helper process, Newton iterations use a sparse solver, and large circuits are compiled into code the .NET JIT can
optimize. Together, most large circuits use 1.5-3x less CPU (the Fender 5e3 about the same), and their slowest blocks
are 3.5-6x faster. See [docs/Performance.md](docs/Performance.md) for how this works, and the measurements.

Key findings (details and measurements in [docs/Performance.md](docs/Performance.md)):

- **The .NET JIT doesn't optimize methods with more than 60 KB of IL** (or more than 2000 locals, 2000 basic blocks,
  or 8000 local variable references). It compiles them with "MinOpts" instead, which keeps every variable in memory,
  and was measured 2.5-2.9x slower on circuits that fit both ways. The code generated for a large circuit is one
  method that exceeds these limits (101 KB of IL for one amp), so large circuits ran unoptimized. They are now split
  into several methods small enough to be optimized.
- **A garbage collection pauses every thread running .NET code, including the audio thread**, for 0.5-8 ms (measured
  on macOS). Solving a large circuit allocates more than 1 GB, so rebuilding it while audio was playing caused
  hundreds of collections. No garbage collector setting fixed this, so circuits are now solved in a separate process.
- **The original compiled each new simulation on the audio thread.** Circuits were solved on a background task, but
  the simulation was compiled the first time it ran, on the audio thread, stopping the audio for 25-36 ms whenever a
  circuit was loaded or a setting or component value changed. Builds (solving and compiling) now run in the
  background.
- **8 Newton iterations (the old default) don't converge on loud guitar signals**: -23 dB (RMS) error compared to the
  converged output on a large amp. 32 iterations converge, and weren't slower, so 32 is the new default.
- **On Apple Silicon, a real time thread that sleeps between audio blocks can run 2.3x slower** unless it tells the
  system its deadlines with an audio workgroup (audio devices' threads do). This matters when measuring (a test host
  must do it to get realistic numbers), and the VST3 plugin's worker thread does it.
- **The sparse solver doesn't help every circuit**: for the Fender 5e3, 97% of the Newton iterations fall back to the
  dense solver.

About the cross-platform port and performance work
--------------------------------------------------

**This work was written by an AI.** The macOS/Linux support, the VST3 plugin, the performance work and these
documents were written by Anthropic's Claude (using Claude Code), directed and tested by a human contributor. The
commits are marked with a `Co-Authored-By: Claude` trailer. Please review them with that in mind.

What was tested, on macOS (Apple M4 Pro):

- The test suites (`Tests/Circuits`, `Tests/Examples`) pass. CI also runs them on Windows, macOS and Linux.
- On all of the test circuits, each new code path was compared sample by sample with the code it replaces: the
  split code with the single method code (48 of 50 bit-identical, the other 2 within the Newton tolerance), and
  solutions from the helper process with solutions solved in the process (bit-identical). With the new default of
  32 Newton iterations, results differ from the old default of 8 where 8 iterations didn't converge.
- The sparse solver matches the dense solver on short test signals, and with a 10 second guitar recording, the
  output of the JCM800, Orange Rockerverb and a large amp is the same as the original's (-71 to -88 dB). The MXR
  Phase 90 differed by -10 to -24 dB, which was the original's error: with the Newton tolerance tightened until
  both converge fully, the sparse and dense solvers agree (-237 dB), and with the normal tolerance the sparse solver
  is within -174 dB of that converged result, but the original dense solver only within -24 dB (see
  [docs/Performance.md](docs/Performance.md#accuracy-compared-to-the-original)).
- The VST3 plugin passes the VST3 SDK's validator, and was tested in a small VST3 host with a guitar recording
  (timing every block, and recording the output to check it for clicks and dropouts), and by hand in REAPER.

What hasn't been tested yet:

- **The LiveSPICE application and the Windows plugin (`LiveSPICEVst`) were changed, but only compiled, not run.**
  The changes (background builds, the solver helper process, the oscilloscope's ring buffers, fades, the new defaults)
  need to be tried on Windows: loading circuits, changing settings and component values while running, the
  oscilloscope, and the plugin in a DAW.
- The cross-platform VST3 plugin on Windows and Linux: the code paths are there, but it hasn't been built or run on
  them.
- The VST3 plugin in other DAWs than REAPER, on Intel Macs, and with sample rates and buffer sizes other than the
  ones tested (48 kHz with 256 samples, 96 kHz with 128 and 256 samples).
- Moving projects between the Windows plugin and the cross-platform VST3 plugin (they use the same state format,
  but it wasn't tried).
- Long sessions: the solver helper process, and the plugin's memory use over hours.

Known issues:

- In the VST3 plugin, loading a different circuit once seemed to keep showing the previous circuit's name. It
  couldn't be reproduced; the plugin logs its events to help find it if it happens again.
- Changing a component value can cause a small click at very small buffer sizes (see
  [LiveSPICEVst3/README.md](LiveSPICEVst3/README.md#known-limitations)).
- The Fender 5e3 isn't faster on average (see [docs/Performance.md](docs/Performance.md)).
