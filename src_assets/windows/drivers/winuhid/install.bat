@echo off
rem Installs the virtual HID driver the virtual Steam Controller is made with (WinUHid).
rem The driver package (WinUHidDriver.inf, .cat, .dll) and the certificate it is signed with are
rem put beside this file when the installer is built. Without them this does nothing, and the
rem host simply offers no virtual Steam Controller.
pushd %~dp0

if not exist "WinUHidDriver.inf" (
    echo No WinUHid driver package here: skipped.
    popd
    exit /b 0
)

set "CERTUTIL=certutil"
where certutil >nul 2>&1 || set "CERTUTIL=%SystemRoot%\System32\certutil.exe"
set "NEFCON=%~dp0..\sudovda\nefconc.exe"

if exist "winuhid.cer" (
    echo ================
    echo Trusting the certificate the WinUHid driver is signed with...
    %CERTUTIL% -addstore -f root "winuhid.cer"
    %CERTUTIL% -addstore -f TrustedPublisher "winuhid.cer"
)

echo ================
echo Removing the old device... An error here is fine on a first install.
"%NEFCON%" --remove-device-node --hardware-id Root\WinUHid --class-guid "4d36e97d-e325-11ce-bfc1-08002be10318"

echo ================
echo Installing the driver...
"%NEFCON%" --create-device-node --class-name System --class-guid "4d36e97d-e325-11ce-bfc1-08002be10318" --hardware-id Root\WinUHid
"%NEFCON%" --install-driver --inf-path "WinUHidDriver.inf"

echo ================
echo Done!
popd
