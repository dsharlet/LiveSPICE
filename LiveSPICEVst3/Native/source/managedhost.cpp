#include "managedhost.h"

#include <coreclr_delegates.h>
#include <hostfxr.h>
#include <nethost.h>

#include <filesystem>
#include <mutex>
#include <vector>

#ifdef _WIN32
#include <windows.h>
#define LSP_STR(s) L##s
#else
#include <dlfcn.h>
#define LSP_STR(s) s
#endif

namespace fs = std::filesystem;

namespace LiveSPICE {

namespace {

std::once_flag loadOnce;
ManagedApi api {};
bool loaded = false;
std::string loadError;

// Path of this module (the plugin binary).
fs::path modulePath ()
{
#ifdef _WIN32
	HMODULE module = nullptr;
	GetModuleHandleExW (GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
	                    reinterpret_cast<LPCWSTR> (&modulePath), &module);
	std::vector<wchar_t> buffer (32768);
	DWORD n = GetModuleFileNameW (module, buffer.data (), static_cast<DWORD> (buffer.size ()));
	return fs::path (std::wstring (buffer.data (), n));
#else
	Dl_info info {};
	if (dladdr (reinterpret_cast<void*> (&modulePath), &info) && info.dli_fname)
		return fs::path (info.dli_fname);
	return {};
#endif
}

void* loadLibrary (const fs::path& path)
{
#ifdef _WIN32
	return LoadLibraryW (path.c_str ());
#else
	return dlopen (path.c_str (), RTLD_NOW | RTLD_LOCAL);
#endif
}

void* getExport (void* library, const char* name)
{
#ifdef _WIN32
	return reinterpret_cast<void*> (GetProcAddress (static_cast<HMODULE> (library), name));
#else
	return dlsym (library, name);
#endif
}

void load ()
{
	// The managed files are in Contents/Resources/managed of the plugin bundle. The binary is in
	// Contents/MacOS (macOS), or Contents/<architecture>-win or -linux.
	fs::path managed = modulePath ().parent_path ().parent_path () / "Resources" / "managed";
	fs::path assembly = managed / "LiveSPICEVst3.Managed.dll";
	fs::path config = managed / "LiveSPICEVst3.Managed.runtimeconfig.json";
	if (!fs::exists (assembly))
	{
		loadError = "Managed plugin files not found in " + managed.string ();
		return;
	}

	// Find and load hostfxr, from the installed .NET runtime.
	std::vector<char_t> hostfxrPath (4096);
	size_t size = hostfxrPath.size ();
	get_hostfxr_parameters parameters {sizeof (get_hostfxr_parameters), assembly.c_str (), nullptr};
	if (get_hostfxr_path (hostfxrPath.data (), &size, &parameters) != 0)
	{
		loadError = "The .NET 8 runtime was not found. Install it from https://dotnet.microsoft.com/download/dotnet/8.0";
		return;
	}
	void* hostfxr = loadLibrary (fs::path (hostfxrPath.data ()));
	if (!hostfxr)
	{
		loadError = "Could not load the .NET host (hostfxr).";
		return;
	}
	auto initialize = reinterpret_cast<hostfxr_initialize_for_runtime_config_fn> (
	    getExport (hostfxr, "hostfxr_initialize_for_runtime_config"));
	auto getDelegate = reinterpret_cast<hostfxr_get_runtime_delegate_fn> (
	    getExport (hostfxr, "hostfxr_get_runtime_delegate"));
	auto close = reinterpret_cast<hostfxr_close_fn> (getExport (hostfxr, "hostfxr_close"));
	if (!initialize || !getDelegate || !close)
	{
		loadError = "The .NET host (hostfxr) is missing functions.";
		return;
	}

	// Start the runtime. If another plugin already started a compatible runtime in this process, this uses it.
	hostfxr_handle context = nullptr;
	int32_t rc = initialize (config.c_str (), nullptr, &context);
	if (rc < 0 || !context)
	{
		loadError = "Could not start the .NET runtime (error " + std::to_string (rc) + ").";
		if (context)
			close (context);
		return;
	}
	load_assembly_and_get_function_pointer_fn loadAssembly = nullptr;
	rc = getDelegate (context, hdt_load_assembly_and_get_function_pointer, reinterpret_cast<void**> (&loadAssembly));
	close (context);
	if (rc < 0 || !loadAssembly)
	{
		loadError = "Could not get the .NET runtime loader (error " + std::to_string (rc) + ").";
		return;
	}

	const char_t* type = LSP_STR ("LiveSPICEVst.NativeExports, LiveSPICEVst3.Managed");
	bool ok = true;
	auto get = [&] (const char_t* name, auto& fn) {
		void* p = nullptr;
		int32_t r = loadAssembly (assembly.c_str (), type, name, UNMANAGEDCALLERSONLY_METHOD, nullptr, &p);
		if (r < 0 || !p)
		{
			ok = false;
			if (loadError.empty ())
				loadError = "Could not load the managed plugin (error " + std::to_string (r) + ").";
		}
		fn = reinterpret_cast<std::remove_reference_t<decltype (fn)>> (p);
	};
	get (LSP_STR ("Create"), api.Create);
	get (LSP_STR ("Destroy"), api.Destroy);
	get (LSP_STR ("Setup"), api.Setup);
	get (LSP_STR ("ProcessFloat"), api.ProcessFloat);
	get (LSP_STR ("ProcessDouble"), api.ProcessDouble);
	get (LSP_STR ("LoadSchematic"), api.LoadSchematic);
	get (LSP_STR ("GetText"), api.GetText);
	get (LSP_STR ("GetProgress"), api.GetProgress);
	get (LSP_STR ("GetControlsVersion"), api.GetControlsVersion);
	get (LSP_STR ("GetControlCount"), api.GetControlCount);
	get (LSP_STR ("GetControlInfo"), api.GetControlInfo);
	get (LSP_STR ("GetControl"), api.GetControl);
	get (LSP_STR ("SetControl"), api.SetControl);
	get (LSP_STR ("GetOversample"), api.GetOversample);
	get (LSP_STR ("SetOversample"), api.SetOversample);
	get (LSP_STR ("GetIterations"), api.GetIterations);
	get (LSP_STR ("SetIterations"), api.SetIterations);
	get (LSP_STR ("SaveState"), api.SaveState);
	get (LSP_STR ("RestoreState"), api.RestoreState);
	loaded = ok;
}

} // namespace

const ManagedApi* managedApi ()
{
	std::call_once (loadOnce, load);
	return loaded ? &api : nullptr;
}

std::string managedLoadError ()
{
	managedApi ();
	return loadError;
}

std::string managedText (intptr_t instance, int32_t which)
{
	const ManagedApi* a = managedApi ();
	if (!a || !instance)
		return {};
	char buffer[1024];
	a->GetText (instance, which, buffer, sizeof (buffer));
	return std::string (buffer);
}

} // namespace LiveSPICE
