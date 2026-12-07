// Hosts the .NET runtime in the plugin, and gives access to the managed part of the plugin
// (../../Managed/NativeExports.cs).
//
// The runtime is the regular (JIT compiling) .NET runtime, so the code LiveSPICE generates for circuits is compiled
// to machine code. It is loaded once per process, and shared by all instances of the plugin.

#pragma once

#include <cstdint>
#include <string>

namespace LiveSPICE {

// Functions exported by the managed library. See NativeExports.cs for documentation.
struct ManagedApi
{
	intptr_t (*Create) ();
	void (*Destroy) (intptr_t);
	void (*Setup) (intptr_t, double sampleRate, int32_t maxBlockSize);
	void (*ProcessFloat) (intptr_t, const float* in, float* out, int32_t n);
	void (*ProcessDouble) (intptr_t, const double* in, double* out, int32_t n);
	int32_t (*LoadSchematic) (intptr_t, const char* pathUtf8);
	int32_t (*GetText) (intptr_t, int32_t which, char* buffer, int32_t capacity);
	double (*GetProgress) (intptr_t);
	int32_t (*GetControlsVersion) (intptr_t);
	int32_t (*GetControlCount) (intptr_t);
	int32_t (*GetControlInfo) (intptr_t, int32_t index, char* name, int32_t capacity);
	double (*GetControl) (intptr_t, int32_t index);
	void (*SetControl) (intptr_t, int32_t index, double value);
	int32_t (*GetOversample) (intptr_t);
	void (*SetOversample) (intptr_t, int32_t);
	int32_t (*GetIterations) (intptr_t);
	void (*SetIterations) (intptr_t, int32_t);
	int32_t (*SaveState) (intptr_t, uint8_t* buffer, int32_t capacity);
	int32_t (*RestoreState) (intptr_t, const uint8_t* buffer, int32_t size);
};

// Texts for ManagedApi::GetText.
enum TextId : int32_t
{
	kTextSchematicName = 0,
	kTextStatus = 1,
	kTextError = 2,
};

// Get the managed API, loading the runtime if necessary. Returns nullptr if it could not be loaded, see
// managedLoadError.
const ManagedApi* managedApi ();

// Description of why the managed API could not be loaded.
std::string managedLoadError ();

// Get a text from the managed API as a std::string.
std::string managedText (intptr_t instance, int32_t which);

} // namespace LiveSPICE
