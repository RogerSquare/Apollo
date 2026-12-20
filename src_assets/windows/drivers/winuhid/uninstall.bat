@echo off
rem Removes the WinUHid device. The driver package stays in Windows' driver store, as the
rem virtual screen driver's does.
pushd %~dp0
"%~dp0..\sudovda\nefconc.exe" --remove-device-node --hardware-id Root\WinUHid --class-guid "4d36e97d-e325-11ce-bfc1-08002be10318"
popd
