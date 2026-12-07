#include "log.h"

#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <ctime>
#include <filesystem>
#include <mutex>
#include <string>

namespace fs = std::filesystem;

namespace LiveSPICE {

namespace {

std::mutex logMutex;

fs::path logPath ()
{
#ifdef _WIN32
	const char* base = std::getenv ("LOCALAPPDATA");
	return base ? fs::path (base) / "LiveSPICE" / "LiveSPICE.log" : fs::path ();
#elif defined(__APPLE__)
	const char* home = std::getenv ("HOME");
	return home ? fs::path (home) / "Library" / "Logs" / "LiveSPICE.log" : fs::path ();
#else
	const char* home = std::getenv ("HOME");
	return home ? fs::path (home) / ".cache" / "LiveSPICE.log" : fs::path ();
#endif
}

} // namespace

void logMessage (const char* format, ...)
{
	char message[2048];
	va_list args;
	va_start (args, format);
	std::vsnprintf (message, sizeof (message), format, args);
	va_end (args);

	std::lock_guard<std::mutex> lock (logMutex);
	static fs::path path = logPath ();
	if (path.empty ())
		return;
	std::error_code ec;
	fs::create_directories (path.parent_path (), ec);
	// Keep the log small: start over when it gets large.
	bool truncate = fs::exists (path, ec) && fs::file_size (path, ec) > 1024 * 1024;
	FILE* f = std::fopen (path.string ().c_str (), truncate ? "w" : "a");
	if (!f)
		return;
	std::time_t now = std::chrono::system_clock::to_time_t (std::chrono::system_clock::now ());
	char time[32];
	std::strftime (time, sizeof (time), "%Y-%m-%d %H:%M:%S", std::localtime (&now));
	std::fprintf (f, "%s %s\n", time, message);
	std::fclose (f);
}

} // namespace LiveSPICE
