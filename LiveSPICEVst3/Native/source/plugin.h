// The LiveSPICE VST3 plugin: a single component (processor and controller in one object) that forwards audio and
// parameters to the managed plugin (LiveSPICEVst3.Managed).

#pragma once

#include "managedhost.h"
#include "runahead.h"

#include "public.sdk/source/vst/vstsinglecomponenteffect.h"

#include <atomic>
#include <string>

namespace LiveSPICE {

// Parameter IDs.
enum ParamId : Steinberg::Vst::ParamID
{
	kParamOversample = 0,
	kParamIterations = 1,
	// Safety buffer of the run ahead buffer (see runahead.h), in addition to a host block. Not automatable.
	kParamLatency = 2,
	// The controls of the circuit (pots and switches), kParamControl0 + i for control i.
	kParamControl0 = 100,
};

// Number of circuit controls exposed as parameters. Must match PluginInstance.MaxControls.
constexpr int kMaxControls = 16;

class Plugin : public Steinberg::Vst::SingleComponentEffect
{
public:
	static const Steinberg::FUID cid;
	static Steinberg::FUnknown* createInstance (void*) { return static_cast<Steinberg::Vst::IAudioProcessor*> (new Plugin ()); }

	Plugin ();
	~Plugin () override;

	// IComponent / IAudioProcessor
	Steinberg::tresult PLUGIN_API initialize (Steinberg::FUnknown* context) override;
	Steinberg::tresult PLUGIN_API terminate () override;
	Steinberg::tresult PLUGIN_API setBusArrangements (Steinberg::Vst::SpeakerArrangement* inputs, Steinberg::int32 numIns,
	                                                  Steinberg::Vst::SpeakerArrangement* outputs, Steinberg::int32 numOuts) override;
	Steinberg::tresult PLUGIN_API canProcessSampleSize (Steinberg::int32 symbolicSampleSize) override;
	Steinberg::tresult PLUGIN_API setupProcessing (Steinberg::Vst::ProcessSetup& setup) override;
	Steinberg::tresult PLUGIN_API setProcessing (Steinberg::TBool) override { return Steinberg::kResultOk; }
	Steinberg::tresult PLUGIN_API setActive (Steinberg::TBool state) override;
	Steinberg::uint32 PLUGIN_API getLatencySamples () override;
	Steinberg::tresult PLUGIN_API process (Steinberg::Vst::ProcessData& data) override;
	Steinberg::tresult PLUGIN_API setState (Steinberg::IBStream* state) override;
	Steinberg::tresult PLUGIN_API getState (Steinberg::IBStream* state) override;

	// IEditController
	Steinberg::IPlugView* PLUGIN_API createView (Steinberg::FIDString name) override;
	Steinberg::tresult PLUGIN_API setParamNormalized (Steinberg::Vst::ParamID id, Steinberg::Vst::ParamValue value) override;
	Steinberg::tresult PLUGIN_API getParamStringByValue (Steinberg::Vst::ParamID id, Steinberg::Vst::ParamValue value,
	                                                     Steinberg::Vst::String128 string) override;

	// For the editor (UI thread).
	const ManagedApi* api () const { return managed; }
	intptr_t instance () const { return handle; }
	bool loadSchematic (const std::string& path);
	// Number of steps of a control parameter (0 if continuous), -1 if the control is not used.
	int controlSteps (int index) const { return index >= 0 && index < kMaxControls ? steps[index] : -1; }
	// Incremented when the controls change.
	int controlsVersion () const { return version.load (); }

	// Values of the list parameters.
	static constexpr int kOversampleValues[] = {1, 2, 3, 4, 6, 8, 12, 16};
	static constexpr int kIterationsValues[] = {1, 2, 4, 8, 16, 32, 64};
	// Safety buffer in samples, 0 runs the simulation on the host's audio thread.
	static constexpr int kLatencyValues[] = {0, 64, 128, 256, 512, 1024};
	static constexpr int kDefaultLatency = 0;

private:
	void applyParameter (Steinberg::Vst::ParamID id, Steinberg::Vst::ParamValue value);
	// Parameter changes for the worker thread of the run ahead buffer. Index 0 is oversample, 1 iterations, then the
	// controls.
	static constexpr int kPendingCount = 2 + kMaxControls;
	static int pendingIndex (Steinberg::Vst::ParamID id);
	static Steinberg::Vst::ParamID pendingParam (int index);
	void applyPending ();
	int totalLatency () const;
	std::atomic<double> pending[kPendingCount];
	std::atomic<uint32_t> pendingMask {0};
	// Update the parameters from the managed plugin after the circuit or state changed, and tell the host.
	void updateParameters ();

	const ManagedApi* managed = nullptr;
	intptr_t handle = 0;
	int steps[kMaxControls];
	double sampleRate = 48000;
	int maxBlock = 1024;
	std::atomic<int> latency {kDefaultLatency};
	std::unique_ptr<RunAhead> runAheadOwner;
	std::atomic<RunAhead*> runAhead {nullptr};
	std::atomic<int> version {0};
};

} // namespace LiveSPICE
