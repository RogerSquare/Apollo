#pragma once

#include <functional>
#include <vector>

#ifndef FILE_DEVICE_UNKNOWN
#define FILE_DEVICE_UNKNOWN 0x00000022
#endif

#include <ddk/d4iface.h>
#include <ddk/d4drvif.h>
#include <sudovda/sudovda.h>

namespace VDISPLAY {
	enum class DRIVER_STATUS {
		UNKNOWN              = 1,
		OK                   = 0,
		FAILED               = -1,
		VERSION_INCOMPATIBLE = -2,
		WATCHDOG_FAILED      = -3
	};

	extern HANDLE SUDOVDA_DRIVER_HANDLE;

	LONG getDeviceSettings(const wchar_t* deviceName, DEVMODEW& devMode);
	LONG changeDisplaySettings(const wchar_t* deviceName, int width, int height, int refresh_rate);
	LONG changeDisplaySettings2(const wchar_t* deviceName, int width, int height, int refresh_rate, bool bApplyIsolated=false);
	// Fork: put deviceName at (0,0) and line every other active display up to its left,
	// top-aligned and touching. Not saved to the Windows display database.
	LONG arrangeOthersLeftOf(const wchar_t* deviceName);
	// Fork: move the windows that sit on one display onto another: one that filled the first
	// fills the second, a maximized one is maximized there, the rest keep their place and size
	// as far as they fit. For replacing a display under a running game. Returns how many moved.
	int moveWindows(const wchar_t* fromDeviceName, const wchar_t* toDeviceName);
	// Fork: the desktop size Windows has the display at right now.
	bool currentDisplayMode(const wchar_t* deviceName, int& width, int& height);
	std::wstring getPrimaryDisplay();
	bool setPrimaryDisplay(const wchar_t* primaryDeviceName);
	bool getDisplayHDRByName(const wchar_t* displayName);
	bool setDisplayHDRByName(const wchar_t* displayName, bool enableAdvancedColor);

	void closeVDisplayDevice();
	DRIVER_STATUS openVDisplayDevice();
	bool startPingThread(std::function<void()> failCb);
	bool setRenderAdapterByName(const std::wstring& adapterName);
	std::wstring createVirtualDisplay(
		const char* s_client_uid,
		const char* s_client_name,
		uint32_t width,
		uint32_t height,
		uint32_t fps,
		const GUID& guid
	);
	bool removeVirtualDisplay(const GUID& guid);

	std::vector<std::wstring> matchDisplay(std::wstring sMatch);
}
