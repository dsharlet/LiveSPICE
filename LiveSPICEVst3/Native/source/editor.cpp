#include "editor.h"
#include "plugin.h"
#include "log.h"

#include "public.sdk/source/vst/utility/stringconvert.h"
#include "public.sdk/source/vst/vstparameters.h"
#include "vstgui/lib/ccolor.h"
#include "vstgui/lib/cdrawcontext.h"
#include "vstgui/lib/cfileselector.h"
#include "vstgui/lib/cframe.h"
#include "vstgui/lib/cviewcontainer.h"
#include "vstgui/lib/controls/cbuttons.h"
#include "vstgui/lib/controls/cknob.h"
#include "vstgui/lib/controls/coptionmenu.h"
#include "vstgui/lib/controls/ctextlabel.h"

#include <algorithm>
#include <cmath>

using namespace VSTGUI;
using namespace Steinberg;
using namespace Steinberg::Vst;

namespace LiveSPICE {

namespace {

constexpr int kWidth = 680;
constexpr int kHeaderHeight = 96;
constexpr int kColumns = 8;
constexpr int kCellWidth = 80;
constexpr int kCellHeight = 104;
constexpr int kRows = (kMaxControls + kColumns - 1) / kColumns;
constexpr int kHeight = kHeaderHeight + kRows * kCellHeight + 16;

constexpr int32_t kTagLoad = 10000;

const CColor kBackground (40, 42, 46);
const CColor kPanel (52, 55, 60);
const CColor kText (225, 225, 225);
const CColor kDimText (150, 150, 155);
const CColor kAccent (90, 170, 255);
const CColor kErrorText (255, 110, 100);

CTextLabel* makeLabel (const CRect& r, const char* text, const CColor& color, CHoriTxtAlign align = kLeftText)
{
	auto* label = new CTextLabel (r, text);
	label->setBackColor (kTransparentCColor);
	label->setFrameColor (kTransparentCColor);
	label->setFontColor (color);
	label->setHoriAlign (align);
	label->setStyle (CParamDisplay::kNoFrame);
	return label;
}

template <size_t N>
COptionMenu* makeMenu (const CRect& r, IControlListener* listener, int32_t tag, const int (&values)[N])
{
	auto* menu = new COptionMenu (r, listener, tag);
	for (int v : values)
		menu->addEntry (std::to_string (v).c_str ());
	menu->setBackColor (kPanel);
	menu->setFrameColor (kDimText);
	menu->setFontColor (kText);
	menu->setHoriAlign (kCenterText);
	return menu;
}

} // namespace

// A bar showing the progress of building the circuit.
class ProgressBar : public CView
{
public:
	using CView::CView;
	void setProgress (double p)
	{
		if (p != progress)
		{
			progress = p;
			invalid ();
		}
	}
	void draw (CDrawContext* context) override
	{
		if (progress < 0)
			return;
		CRect r = getViewSize ();
		context->setFillColor (kPanel);
		context->drawRect (r, kDrawFilled);
		CRect done = r;
		done.setWidth (r.getWidth () * std::clamp (progress, 0.0, 1.0));
		context->setFillColor (kAccent);
		context->drawRect (done, kDrawFilled);
		setDirty (false);
	}

private:
	double progress = -1;
};

Editor::Editor (Plugin* plugin) : VSTGUIEditor (plugin), plugin (plugin)
{
	ViewRect r (0, 0, kWidth, kHeight);
	setRect (r);
	setIdleRate (100);
}

bool PLUGIN_API Editor::open (void* parent, const PlatformType& platformType)
{
	if (frame)
		return false;

	frame = new CFrame (CRect (0, 0, kWidth, kHeight), this);
	frame->setBackgroundColor (kBackground);

	auto* load = new CTextButton (CRect (12, 12, 132, 36), this, kTagLoad, "Load circuit...");
	frame->addView (load);

	nameLabel = makeLabel (CRect (144, 12, kWidth - 12, 36), "", kText);
	nameLabel->setFont (kNormalFontBig);
	frame->addView (nameLabel);

	frame->addView (makeLabel (CRect (12, 46, 92, 66), "Oversample", kDimText));
	oversampleMenu = makeMenu (CRect (94, 46, 144, 66), this, kParamOversample, Plugin::kOversampleValues);
	frame->addView (oversampleMenu);
	frame->addView (makeLabel (CRect (160, 46, 230, 66), "Iterations", kDimText));
	iterationsMenu = makeMenu (CRect (232, 46, 282, 66), this, kParamIterations, Plugin::kIterationsValues);
	frame->addView (iterationsMenu);

	frame->addView (makeLabel (CRect (298, 46, 382, 66), "Safety buffer", kDimText));
	latencyMenu = new COptionMenu (CRect (384, 46, 484, 66), this, kParamLatency);
	for (int v : Plugin::kLatencyValues)
		latencyMenu->addEntry (v == 0 ? "Off" : (std::to_string (v) + " samples").c_str ());
	latencyMenu->setBackColor (kPanel);
	latencyMenu->setFrameColor (kDimText);
	latencyMenu->setFontColor (kText);
	latencyMenu->setHoriAlign (kCenterText);
	frame->addView (latencyMenu);

	progress = new ProgressBar (CRect (500, 52, 620, 60));
	frame->addView (progress);
	statusLabel = makeLabel (CRect (12, 70, kWidth - 12, 90), "", kDimText);
	frame->addView (statusLabel);

	controlsView = new CViewContainer (CRect (0, kHeaderHeight, kWidth, kHeight));
	controlsView->setBackgroundColor (kBackground);
	frame->addView (controlsView);

	frame->open (parent, platformType);
	controlsVersion = -1;
	update ();
	return true;
}

void PLUGIN_API Editor::close ()
{
	if (frame)
	{
		frame->forget ();
		frame = nullptr;
	}
	nameLabel = statusLabel = nullptr;
	progress = nullptr;
	oversampleMenu = iterationsMenu = latencyMenu = nullptr;
	controlsView = nullptr;
	controls.clear ();
}

bool Editor::isParameter (VSTGUI_INT32 tag) const
{
	return tag == kParamOversample || tag == kParamIterations || tag == kParamLatency ||
	       (tag >= kParamControl0 && tag < kParamControl0 + kMaxControls);
}

void Editor::beginEdit (VSTGUI_INT32 index)
{
	if (isParameter (index))
	{
		++editing;
		VSTGUIEditor::beginEdit (index);
	}
}

void Editor::endEdit (VSTGUI_INT32 index)
{
	if (isParameter (index))
	{
		VSTGUIEditor::endEdit (index);
		--editing;
	}
}

void Editor::valueChanged (CControl* control)
{
	int32_t tag = control->getTag ();
	if (tag == kTagLoad)
	{
		if (control->getValue () >= 0.5f)
			loadSchematic ();
		return;
	}
	if (!isParameter (tag))
		return;

	ParamValue value;
	if (auto* menu = dynamic_cast<COptionMenu*> (control))
	{
		int32_t n = menu->getNbEntries ();
		value = n > 1 ? static_cast<ParamValue> (menu->getCurrentIndex ()) / (n - 1) : 0;
	}
	else
	{
		value = control->getValueNormalized ();
	}
	plugin->setParamNormalized (tag, value);
	plugin->performEdit (tag, value);
}

void Editor::loadSchematic ()
{
	if (!frame)
		return;
	auto* selector = CNewFileSelector::create (frame, CNewFileSelector::kSelectFile);
	if (!selector)
		return;
	selector->setTitle ("Load LiveSPICE circuit");
	selector->addFileExtension (CFileExtension ("LiveSPICE schematic", "schx"));
	selector->run ([this] (CNewFileSelector* s) {
		logMessage ("[%p] file selector: %d files", static_cast<void*> (plugin), static_cast<int> (s->getNumSelectedFiles ()));
		if (s->getNumSelectedFiles () > 0)
		{
			plugin->loadSchematic (s->getSelectedFile (0));
			update ();
		}
	});
	selector->forget ();
}

void Editor::buildControls ()
{
	controlsView->removeAll ();
	controls.clear ();

	for (int i = 0; i < kMaxControls; ++i)
	{
		int steps = plugin->controlSteps (i);
		if (steps < 0)
			continue;
		ParamID id = kParamControl0 + i;
		int x = 12 + (i % kColumns) * kCellWidth;
		int y = 8 + (i / kColumns) * kCellHeight;

		std::string name;
		if (Parameter* p = plugin->getParameterObject (id))
			name = VST3::StringConvert::convert (p->getInfo ().title);
		CTextLabel* label = makeLabel (CRect (x, y + 72, x + kCellWidth - 8, y + 90), name.c_str (), kText, kCenterText);
		label->setFont (kNormalFontSmall);
		controlsView->addView (label);

		CControl* control;
		if (steps == 0)
		{
			auto* knob = new CKnob (CRect (x + 8, y, x + 64, y + 56), this, id, nullptr, nullptr);
			knob->setDrawStyle (CKnob::kCoronaDrawing | CKnob::kCoronaOutline | CKnob::kCoronaLineDashDot |
			                    CKnob::kHandleCircleDrawing);
			knob->setCoronaColor (kAccent);
			knob->setColorShadowHandle (kPanel);
			knob->setColorHandle (kText);
			knob->setHandleLineWidth (2.0);
			knob->setCoronaInset (2);
			control = knob;
		}
		else if (steps == 1)
		{
			auto* button = new CTextButton (CRect (x + 8, y + 16, x + 64, y + 40), this, id, "Off",
			                                CTextButton::kOnOffStyle);
			button->setTitle ("On/Off");
			control = button;
		}
		else
		{
			auto* menu = new COptionMenu (CRect (x + 4, y + 16, x + 68, y + 40), this, id);
			for (int s = 0; s <= steps; ++s)
				menu->addEntry (std::to_string (s + 1).c_str ());
			menu->setBackColor (kPanel);
			menu->setFrameColor (kDimText);
			menu->setFontColor (kText);
			menu->setHoriAlign (kCenterText);
			control = menu;
		}
		controlsView->addView (control);
		controls.push_back (control);
	}
	controlsView->invalid ();
}

void Editor::update ()
{
	if (!frame)
		return;

	const ManagedApi* api = plugin->api ();
	if (!api)
	{
		nameLabel->setText ("LiveSPICE could not start");
		statusLabel->setFontColor (kErrorText);
		statusLabel->setText (managedLoadError ().c_str ());
		return;
	}

	intptr_t instance = plugin->instance ();
	std::string name = managedText (instance, kTextSchematicName);
	nameLabel->setText (name.empty () ? "No circuit loaded" : name.c_str ());

	std::string error = managedText (instance, kTextError);
	double p = api->GetProgress (instance);
	progress->setProgress (p);
	if (!error.empty ())
	{
		statusLabel->setFontColor (kErrorText);
		statusLabel->setText (error.c_str ());
	}
	else
	{
		statusLabel->setFontColor (kDimText);
		std::string status = managedText (instance, kTextStatus);
		statusLabel->setText (status.c_str ());
	}

	if (controlsVersion != plugin->controlsVersion ())
	{
		controlsVersion = plugin->controlsVersion ();
		buildControls ();
	}

	// Show the parameter values (they may be changed by the host), unless the user is editing them.
	if (editing == 0)
	{
		auto showMenu = [&] (COptionMenu* menu, ParamID id) {
			int32_t n = menu->getNbEntries ();
			int32_t index = static_cast<int32_t> (std::lround (plugin->getParamNormalized (id) * (n - 1)));
			if (index != menu->getCurrentIndex ())
				menu->setCurrent (index);
		};
		showMenu (oversampleMenu, kParamOversample);
		showMenu (iterationsMenu, kParamIterations);
		showMenu (latencyMenu, kParamLatency);
		for (CControl* control : controls)
		{
			ParamID id = control->getTag ();
			if (auto* menu = dynamic_cast<COptionMenu*> (control))
			{
				showMenu (menu, id);
			}
			else
			{
				float value = static_cast<float> (plugin->getParamNormalized (id));
				if (value != control->getValueNormalized ())
				{
					control->setValueNormalized (value);
					control->invalid ();
				}
			}
		}
	}
}

CMessageResult Editor::notify (CBaseObject* sender, const char* message)
{
	if (message == CVSTGUITimer::kMsgTimer)
		update ();
	return VSTGUIEditor::notify (sender, message);
}

} // namespace LiveSPICE
