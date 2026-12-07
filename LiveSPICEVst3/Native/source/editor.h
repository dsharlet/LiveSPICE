// The editor of the plugin, made with VSTGUI (part of the VST3 SDK, works on macOS, Windows and Linux).

#pragma once

#include "public.sdk/source/vst/vstguieditor.h"
#include "vstgui/lib/controls/icontrollistener.h"

#include <string>
#include <vector>

namespace VSTGUI {
class CControl;
class COptionMenu;
class CTextLabel;
class CViewContainer;
} // namespace VSTGUI

namespace LiveSPICE {

class Plugin;
class ProgressBar;

class Editor : public Steinberg::Vst::VSTGUIEditor, public VSTGUI::IControlListener
{
public:
	explicit Editor (Plugin* plugin);

	bool PLUGIN_API open (void* parent, const VSTGUI::PlatformType& platformType) override;
	void PLUGIN_API close () override;

	// VSTGUIEditorInterface: only the parameters of the plugin are edited (not the buttons of the editor).
	void beginEdit (VSTGUI_INT32 index) override;
	void endEdit (VSTGUI_INT32 index) override;

	// IControlListener
	void valueChanged (VSTGUI::CControl* control) override;

	// Idle timer of VSTGUIEditor.
	VSTGUI::CMessageResult notify (VSTGUI::CBaseObject* sender, const char* message) override;

private:
	bool isParameter (VSTGUI_INT32 tag) const;
	void loadSchematic ();
	// Create the controls of the circuit.
	void buildControls ();
	// Update the editor from the plugin.
	void update ();

	Plugin* plugin;
	VSTGUI::CTextLabel* nameLabel = nullptr;
	VSTGUI::CTextLabel* statusLabel = nullptr;
	ProgressBar* progress = nullptr;
	VSTGUI::COptionMenu* oversampleMenu = nullptr;
	VSTGUI::COptionMenu* iterationsMenu = nullptr;
	VSTGUI::COptionMenu* latencyMenu = nullptr;
	VSTGUI::CViewContainer* controlsView = nullptr;
	// The controls of the circuit, with their parameter id as tag.
	std::vector<VSTGUI::CControl*> controls;
	int controlsVersion = -1;
	int editing = 0;
};

} // namespace LiveSPICE
