#include "plugin.h"
#include "editor.h"
#include "log.h"

#include "pluginterfaces/base/ibstream.h"
#include "pluginterfaces/vst/ivstparameterchanges.h"
#include "public.sdk/source/vst/utility/stringconvert.h"
#include "public.sdk/source/vst/vstparameters.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <vector>

using namespace Steinberg;
using namespace Steinberg::Vst;

namespace LiveSPICE {

const FUID Plugin::cid (0x4C535056, 0x33A1B2C3, 0x9D8E7F60, 0x5A4B3C2D);

namespace {

// Header of the state, followed by the state of the managed plugin (the same XML as the Windows plugin).
constexpr char kStateMagic[4] = {'L', 'S', 'P', '3'};
constexpr int32 kStateVersion = 2;

template <size_t N>
int nearestIndex (const int (&values)[N], int value)
{
	int best = 0;
	for (int i = 1; i < static_cast<int> (N); ++i)
		if (std::abs (values[i] - value) < std::abs (values[best] - value))
			best = i;
	return best;
}

template <size_t N>
int valueOf (const int (&values)[N], ParamValue normalized)
{
	int i = static_cast<int> (std::lround (normalized * (N - 1)));
	return values[std::clamp (i, 0, static_cast<int> (N) - 1)];
}

template <size_t N>
ParamValue normalizedOf (const int (&values)[N], int value)
{
	return static_cast<ParamValue> (nearestIndex (values, value)) / (N - 1);
}

void setTitle (ParameterInfo& info, const std::string& title)
{
	std::u16string s = VST3::StringConvert::convert (title);
	size_t n = std::min (s.size (), static_cast<size_t> (127));
	for (size_t i = 0; i < n; ++i)
		info.title[i] = static_cast<TChar> (s[i]);
	info.title[n] = 0;
	n = std::min (n, static_cast<size_t> (127));
	for (size_t i = 0; i < n; ++i)
		info.shortTitle[i] = info.title[i];
	info.shortTitle[n] = 0;
}

} // namespace

Plugin::Plugin ()
{
	std::fill (std::begin (steps), std::end (steps), -1);
}

Plugin::~Plugin () = default;

tresult PLUGIN_API Plugin::initialize (FUnknown* context)
{
	tresult result = SingleComponentEffect::initialize (context);
	if (result != kResultOk)
		return result;

	addAudioInput (STR16 ("Input"), SpeakerArr::kMono);
	addAudioOutput (STR16 ("Output"), SpeakerArr::kStereo);

	auto* oversample = new StringListParameter (STR16 ("Oversample"), kParamOversample);
	for (int v : kOversampleValues)
		oversample->appendString (VST3::StringConvert::convert (std::to_string (v)).c_str ());
	parameters.addParameter (oversample);

	auto* iterations = new StringListParameter (STR16 ("Iterations"), kParamIterations);
	for (int v : kIterationsValues)
		iterations->appendString (VST3::StringConvert::convert (std::to_string (v)).c_str ());
	parameters.addParameter (iterations);

	auto* latencyParameter = new StringListParameter (STR16 ("Safety buffer"), kParamLatency, nullptr, ParameterInfo::kIsList);
	for (int v : kLatencyValues)
		latencyParameter->appendString (VST3::StringConvert::convert (v == 0 ? std::string ("Off") : std::to_string (v) + " samples").c_str ());
	latencyParameter->setNormalized (normalizedOf (kLatencyValues, kDefaultLatency));
	parameters.addParameter (latencyParameter);

	for (int i = 0; i < kMaxControls; ++i)
	{
		std::u16string title = VST3::StringConvert::convert ("Control " + std::to_string (i + 1));
		parameters.addParameter (reinterpret_cast<const TChar*> (title.c_str ()), nullptr, 0, 0.5,
		                         ParameterInfo::kCanAutomate, kParamControl0 + i);
	}

	// Loading the managed plugin starts the .NET runtime (once per process).
	managed = managedApi ();
	if (managed)
		handle = managed->Create ();
	logMessage ("[%p] initialize: %s", static_cast<void*> (this),
	            managed ? (handle ? "ok" : "could not create the managed instance") : managedLoadError ().c_str ());
	updateParameters ();
	return kResultOk;
}

tresult PLUGIN_API Plugin::terminate ()
{
	if (managed && handle)
		managed->Destroy (handle);
	handle = 0;
	return SingleComponentEffect::terminate ();
}

tresult PLUGIN_API Plugin::setBusArrangements (SpeakerArrangement* inputs, int32 numIns, SpeakerArrangement* outputs,
                                               int32 numOuts)
{
	// Mono or stereo in and out. The circuit is mono: it uses the first input channel, and the output is copied
	// to all output channels.
	if (numIns != 1 || numOuts != 1)
		return kResultFalse;
	int32 in = SpeakerArr::getChannelCount (inputs[0]);
	int32 out = SpeakerArr::getChannelCount (outputs[0]);
	if (in < 1 || in > 2 || out < 1 || out > 2)
		return kResultFalse;
	removeAudioBusses ();
	addAudioInput (STR16 ("Input"), inputs[0]);
	addAudioOutput (STR16 ("Output"), outputs[0]);
	return kResultTrue;
}

tresult PLUGIN_API Plugin::canProcessSampleSize (int32 symbolicSampleSize)
{
	return symbolicSampleSize == kSample32 || symbolicSampleSize == kSample64 ? kResultTrue : kResultFalse;
}

tresult PLUGIN_API Plugin::setupProcessing (ProcessSetup& setup)
{
	sampleRate = setup.sampleRate;
	maxBlock = setup.maxSamplesPerBlock;
	if (managed && handle)
		managed->Setup (handle, setup.sampleRate, setup.maxSamplesPerBlock);
	return SingleComponentEffect::setupProcessing (setup);
}

tresult PLUGIN_API Plugin::setActive (TBool state)
{
	// Stop the worker of the run ahead buffer, if any. The host doesn't call process while inactive.
	runAhead.store (nullptr);
	if (runAheadOwner)
	{
		logMessage ("[%p] run ahead buffer: latency %d, %llu samples were late", static_cast<void*> (this),
		            runAheadOwner->latency (), static_cast<unsigned long long> (runAheadOwner->underruns ()));
		runAheadOwner.reset ();
	}

	int samples = totalLatency ();
	if (state && samples > 0 && managed && handle)
	{
		const ManagedApi* api = managed;
		intptr_t instance = handle;
		runAheadOwner.reset (new RunAhead (
		    samples, maxBlock, sampleRate,
		    [api, instance] (const double* in, double* out, int n) { api->ProcessDouble (instance, in, out, n); },
		    [this] { applyPending (); }));
		runAhead.store (runAheadOwner.get ());
	}
	return SingleComponentEffect::setActive (state);
}

// The run ahead buffer needs a host block of latency, so the worker has the previous block to process while the
// host's audio thread handles the current one, plus the safety buffer, which is how late the worker can be.
int Plugin::totalLatency () const
{
	int extra = latency.load ();
	return extra > 0 ? maxBlock + extra : 0;
}

uint32 PLUGIN_API Plugin::getLatencySamples ()
{
	return static_cast<uint32> (totalLatency ());
}

tresult PLUGIN_API Plugin::setParamNormalized (ParamID id, ParamValue value)
{
	tresult result = SingleComponentEffect::setParamNormalized (id, value);
	if (id == kParamLatency)
	{
		int samples = valueOf (kLatencyValues, value);
		if (latency.exchange (samples) != samples && componentHandler)
			componentHandler->restartComponent (kLatencyChanged);
	}
	return result;
}

int Plugin::pendingIndex (ParamID id)
{
	if (id == kParamOversample)
		return 0;
	if (id == kParamIterations)
		return 1;
	if (id >= kParamControl0 && id < kParamControl0 + kMaxControls)
		return 2 + static_cast<int> (id - kParamControl0);
	return -1;
}

ParamID Plugin::pendingParam (int index)
{
	return index == 0 ? kParamOversample : index == 1 ? kParamIterations : kParamControl0 + (index - 2);
}

void Plugin::applyPending ()
{
	uint32_t mask = pendingMask.exchange (0, std::memory_order_acquire);
	for (int i = 0; mask; ++i, mask >>= 1)
		if (mask & 1)
			applyParameter (pendingParam (i), pending[i].load (std::memory_order_relaxed));
}

void Plugin::applyParameter (ParamID id, ParamValue value)
{
	if (!managed || !handle)
		return;
	if (id == kParamOversample)
		managed->SetOversample (handle, valueOf (kOversampleValues, value));
	else if (id == kParamIterations)
		managed->SetIterations (handle, valueOf (kIterationsValues, value));
	else if (id >= kParamControl0 && id < kParamControl0 + kMaxControls)
		managed->SetControl (handle, static_cast<int32_t> (id - kParamControl0), value);
}

tresult PLUGIN_API Plugin::process (ProcessData& data)
{
	// Parameter changes. The circuit is only rebuilt for the last value of each parameter in the block.
	if (IParameterChanges* changes = data.inputParameterChanges)
	{
		for (int32 i = 0; i < changes->getParameterCount (); ++i)
		{
			IParamValueQueue* queue = changes->getParameterData (i);
			if (!queue || queue->getPointCount () <= 0)
				continue;
			int32 offset;
			ParamValue value;
			if (queue->getPoint (queue->getPointCount () - 1, offset, value) != kResultOk)
				continue;
			ParamID id = queue->getParameterId ();
			int index = pendingIndex (id);
			if (runAhead.load (std::memory_order_relaxed) && index >= 0)
			{
				// Applied by the worker thread, the audio thread doesn't call managed code.
				pending[index].store (value, std::memory_order_relaxed);
				pendingMask.fetch_or (1u << index, std::memory_order_release);
			}
			else
			{
				applyParameter (id, value);
			}
		}
	}

	if (data.numSamples <= 0 || data.numInputs < 1 || data.numOutputs < 1 || data.outputs[0].numChannels < 1)
		return kResultOk;

	AudioBusBuffers& in = data.inputs[0];
	AudioBusBuffers& out = data.outputs[0];
	int32 n = data.numSamples;
	bool run = managed && handle && in.numChannels > 0;
	RunAhead* ahead = runAhead.load (std::memory_order_relaxed);
	if (data.symbolicSampleSize == kSample32)
	{
		float* y = out.channelBuffers32[0];
		const float* x = in.numChannels > 0 ? in.channelBuffers32[0] : nullptr;
		if (ahead)
			ahead->process (x, y, n);
		else if (run)
			managed->ProcessFloat (handle, x, y, n);
		else if (x)
			std::memmove (y, x, n * sizeof (float));
		else
			std::memset (y, 0, n * sizeof (float));
		for (int32 c = 1; c < out.numChannels; ++c)
			std::memcpy (out.channelBuffers32[c], y, n * sizeof (float));
	}
	else
	{
		double* y = out.channelBuffers64[0];
		const double* x = in.numChannels > 0 ? in.channelBuffers64[0] : nullptr;
		if (ahead)
			ahead->process (x, y, n);
		else if (run)
			managed->ProcessDouble (handle, x, y, n);
		else if (x)
			std::memmove (y, x, n * sizeof (double));
		else
			std::memset (y, 0, n * sizeof (double));
		for (int32 c = 1; c < out.numChannels; ++c)
			std::memcpy (out.channelBuffers64[c], y, n * sizeof (double));
	}
	out.silenceFlags = 0;
	return kResultOk;
}

tresult PLUGIN_API Plugin::getState (IBStream* state)
{
	if (!state)
		return kInvalidArgument;
	std::vector<uint8_t> data;
	if (managed && handle)
	{
		int32_t size = managed->SaveState (handle, nullptr, 0);
		data.resize (size);
		if (size > 0)
			managed->SaveState (handle, data.data (), size);
	}
	int32 size = static_cast<int32> (data.size ());
	logMessage ("[%p] getState: %d bytes, circuit '%s'", static_cast<void*> (this), size,
	            managedText (handle, kTextSchematicName).c_str ());
	state->write (const_cast<char*> (kStateMagic), sizeof (kStateMagic), nullptr);
	state->write (const_cast<int32*> (&kStateVersion), sizeof (kStateVersion), nullptr);
	int32 latencySamples = latency.load ();
	state->write (&latencySamples, sizeof (latencySamples), nullptr);
	state->write (&size, sizeof (size), nullptr);
	if (size > 0)
		state->write (data.data (), size, nullptr);
	return kResultOk;
}

tresult PLUGIN_API Plugin::setState (IBStream* state)
{
	if (!state)
		return kInvalidArgument;
	char magic[4] {};
	int32 stateVersion = 0, size = 0, read = 0;
	if (state->read (magic, sizeof (magic), &read) != kResultOk || read != sizeof (magic) ||
	    std::memcmp (magic, kStateMagic, sizeof (magic)) != 0)
		return kResultFalse;
	state->read (&stateVersion, sizeof (stateVersion), &read);
	if (stateVersion >= 2)
	{
		int32 latencySamples = kDefaultLatency;
		if (state->read (&latencySamples, sizeof (latencySamples), &read) == kResultOk && read == sizeof (latencySamples))
			setParamNormalized (kParamLatency, normalizedOf (kLatencyValues, latencySamples));
	}
	state->read (&size, sizeof (size), &read);
	if (read != sizeof (size) || size < 0 || size > 64 * 1024 * 1024)
		return kResultFalse;
	std::vector<uint8_t> data (size);
	if (size > 0 && (state->read (data.data (), size, &read) != kResultOk || read != size))
		return kResultFalse;

	if (managed && handle && size > 0)
	{
		int32_t ok = managed->RestoreState (handle, data.data (), size);
		logMessage ("[%p] setState: %d bytes, %s, circuit '%s' %s", static_cast<void*> (this), size, ok ? "ok" : "failed",
		            managedText (handle, kTextSchematicName).c_str (), managedText (handle, kTextError).c_str ());
	}
	updateParameters ();
	return kResultOk;
}

bool Plugin::loadSchematic (const std::string& path)
{
	if (!managed || !handle)
		return false;
	bool ok = managed->LoadSchematic (handle, path.c_str ()) != 0;
	logMessage ("[%p] loadSchematic '%s': %s, circuit '%s' %s", static_cast<void*> (this), path.c_str (),
	            ok ? "ok" : "failed", managedText (handle, kTextSchematicName).c_str (),
	            managedText (handle, kTextError).c_str ());
	updateParameters ();
	if (componentHandler2)
		componentHandler2->setDirty (true);
	return ok;
}

void Plugin::updateParameters ()
{
	if (managed && handle)
	{
		setParamNormalized (kParamOversample, normalizedOf (kOversampleValues, managed->GetOversample (handle)));
		setParamNormalized (kParamIterations, normalizedOf (kIterationsValues, managed->GetIterations (handle)));
	}

	int count = managed && handle ? managed->GetControlCount (handle) : 0;
	for (int i = 0; i < kMaxControls; ++i)
	{
		Parameter* parameter = getParameterObject (kParamControl0 + i);
		if (!parameter)
			continue;
		ParameterInfo& info = parameter->getInfo ();
		if (i < count)
		{
			char name[256];
			steps[i] = managed->GetControlInfo (handle, i, name, sizeof (name));
			setTitle (info, name);
			info.stepCount = std::max (0, steps[i]);
			parameter->setNormalized (managed->GetControl (handle, i));
		}
		else
		{
			steps[i] = -1;
			setTitle (info, "Control " + std::to_string (i + 1) + " (unused)");
			info.stepCount = 0;
		}
	}
	++version;

	if (componentHandler)
		componentHandler->restartComponent (kParamTitlesChanged | kParamValuesChanged);
}

tresult PLUGIN_API Plugin::getParamStringByValue (ParamID id, ParamValue value, String128 string)
{
	if (id >= kParamControl0 && id < kParamControl0 + kMaxControls)
	{
		int s = steps[id - kParamControl0];
		std::string text;
		if (s < 0)
			text = "-";
		else if (s == 1)
			text = value >= 0.5 ? "On" : "Off";
		else if (s > 1)
			text = std::to_string (std::lround (value * s) + 1) + " / " + std::to_string (s + 1);
		else
			text = std::to_string (static_cast<int> (std::lround (value * 100))) + " %";
		std::u16string u = VST3::StringConvert::convert (text);
		size_t n = std::min (u.size (), static_cast<size_t> (127));
		for (size_t i = 0; i < n; ++i)
			string[i] = static_cast<TChar> (u[i]);
		string[n] = 0;
		return kResultOk;
	}
	return SingleComponentEffect::getParamStringByValue (id, value, string);
}

IPlugView* PLUGIN_API Plugin::createView (FIDString name)
{
	if (name && std::strcmp (name, ViewType::kEditor) == 0)
		return new Editor (this);
	return nullptr;
}

} // namespace LiveSPICE
