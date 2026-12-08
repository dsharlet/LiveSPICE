// A small log of plugin events (loading circuits, state changes), to diagnose problems in hosts. It is written to
// ~/Library/Logs/LiveSPICE.log on macOS, %LOCALAPPDATA%\LiveSPICE\LiveSPICE.log on Windows, and
// ~/.cache/LiveSPICE.log on Linux. Never call this from the audio thread.

#pragma once

namespace LiveSPICE {

void logMessage (const char* format, ...)
#if defined(__GNUC__) || defined(__clang__)
    __attribute__ ((format (printf, 1, 2)))
#endif
    ;

} // namespace LiveSPICE
