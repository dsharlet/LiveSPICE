#include "plugin.h"
#include "version.h"

#include "public.sdk/source/main/pluginfactory.h"
#include "pluginterfaces/vst/ivstaudioprocessor.h"

using namespace Steinberg;
using namespace Steinberg::Vst;

BEGIN_FACTORY_DEF (LIVESPICE_COMPANY, LIVESPICE_URL, LIVESPICE_EMAIL)

DEF_CLASS2 (INLINE_UID_FROM_FUID (LiveSPICE::Plugin::cid),
            PClassInfo::kManyInstances,
            kVstAudioEffectClass,
            "LiveSPICE",
            0, // Single component effects are not distributable.
            PlugType::kFx,
            LIVESPICE_VERSION,
            kVstVersionString,
            LiveSPICE::Plugin::createInstance)

END_FACTORY
