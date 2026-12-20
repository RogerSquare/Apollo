# windows specific packaging
install(TARGETS sunshine RUNTIME DESTINATION "." COMPONENT application)

# Hardening: include zlib1.dll (loaded via LoadLibrary() in openssl's libcrypto.a)
install(FILES "${ZLIB}" DESTINATION "." COMPONENT application)

# ViGEmBus installer
set(VIGEMBUS_INSTALLER "${CMAKE_BINARY_DIR}/vigembus_installer.exe")
file(DOWNLOAD
        "https://github.com/nefarius/ViGEmBus/releases/download/v1.21.442.0/ViGEmBus_1.21.442_x64_x86_arm64.exe"
        ${VIGEMBUS_INSTALLER}
        SHOW_PROGRESS
        EXPECTED_HASH SHA256=155c50f1eec07bdc28d2f61a3e3c2c6c132fee7328412de224695f89143316bc
        TIMEOUT 60
)
install(FILES ${VIGEMBUS_INSTALLER}
        DESTINATION "scripts"
        RENAME "vigembus_installer.exe"
        COMPONENT gamepad)

# Adding tools
install(TARGETS dxgi-info RUNTIME DESTINATION "tools" COMPONENT dxgi)
install(TARGETS audio-info RUNTIME DESTINATION "tools" COMPONENT audio)

# Mandatory tools
install(TARGETS sunshinesvc RUNTIME DESTINATION "tools" COMPONENT application)

# Drivers
install(DIRECTORY "${SUNSHINE_SOURCE_ASSETS_DIR}/windows/drivers/sudovda"
        DESTINATION "drivers"
        COMPONENT sudovda)
# Fork: the driver's two programs, SudoVDA.dll and nefconc.exe, are not in the repository (it
# ignores every .dll and .exe). scripts/fork/package.ps1 puts them in package-extra after
# checking the DLL against the driver's signed catalog.
install(DIRECTORY "${CMAKE_BINARY_DIR}/package-extra/sudovda/"
        DESTINATION "drivers/sudovda"
        COMPONENT sudovda
        OPTIONAL)

# Fork: the virtual Steam Controller's driver. Its install scripts are in the tree. The driver
# package, the certificate it is signed with and WinUHid.dll are products of the WinUHid
# project: scripts/fork/package.ps1 puts them in package-extra when there is such a build, and
# an installer built without them simply offers no virtual Steam Controller.
install(DIRECTORY "${SUNSHINE_SOURCE_ASSETS_DIR}/windows/drivers/winuhid"
        DESTINATION "drivers"
        COMPONENT winuhid)
install(DIRECTORY "${CMAKE_BINARY_DIR}/package-extra/winuhid/"
        DESTINATION "drivers/winuhid"
        COMPONENT winuhid
        OPTIONAL)
install(FILES "${CMAKE_BINARY_DIR}/package-extra/WinUHid.dll"
        DESTINATION "."
        COMPONENT winuhid
        OPTIONAL)

# Fork: the tray app, published with everything it needs to run (scripts/fork/package.ps1).
install(DIRECTORY "${CMAKE_BINARY_DIR}/package-extra/tray/"
        DESTINATION "tray"
        COMPONENT tray
        OPTIONAL)

# Fork: first-install defaults, the script that closes a Steam game on quit, the licence.
install(DIRECTORY "${SUNSHINE_SOURCE_ASSETS_DIR}/windows/misc/setup/"
        DESTINATION "scripts"
        COMPONENT assets)
install(FILES "${CMAKE_SOURCE_DIR}/scripts/fork/close-steam-game.ps1"
        DESTINATION "scripts"
        COMPONENT assets)
install(FILES "${CMAKE_SOURCE_DIR}/LICENSE" "${CMAKE_SOURCE_DIR}/NOTICE"
        DESTINATION "."
        COMPONENT application)

# Fork: the scripts are copied into the build with the product's names filled in
# (cmake/prep/branding.cmake) and installed from there.
brand_configure_scripts("${SUNSHINE_SOURCE_ASSETS_DIR}/windows/misc/service" BRANDED_SERVICE_SCRIPTS)
brand_configure_scripts("${SUNSHINE_SOURCE_ASSETS_DIR}/windows/misc/migration" BRANDED_MIGRATION_SCRIPTS)
brand_configure_scripts("${SUNSHINE_SOURCE_ASSETS_DIR}/windows/misc/path" BRANDED_PATH_SCRIPTS)
brand_configure_scripts("${SUNSHINE_SOURCE_ASSETS_DIR}/windows/misc/autostart" BRANDED_AUTOSTART_SCRIPTS)
brand_configure_scripts("${SUNSHINE_SOURCE_ASSETS_DIR}/windows/misc/firewall" BRANDED_FIREWALL_SCRIPTS)

# Mandatory scripts
install(DIRECTORY "${BRANDED_SERVICE_SCRIPTS}"
        DESTINATION "scripts"
        COMPONENT assets)
install(DIRECTORY "${BRANDED_MIGRATION_SCRIPTS}"
        DESTINATION "scripts"
        COMPONENT assets)
install(DIRECTORY "${BRANDED_PATH_SCRIPTS}"
        DESTINATION "scripts"
        COMPONENT assets)

# Configurable options for the service
install(DIRECTORY "${BRANDED_AUTOSTART_SCRIPTS}"
        DESTINATION "scripts"
        COMPONENT autostart)

# scripts
install(DIRECTORY "${BRANDED_FIREWALL_SCRIPTS}"
        DESTINATION "scripts"
        COMPONENT firewall)
install(DIRECTORY "${SUNSHINE_SOURCE_ASSETS_DIR}/windows/misc/gamepad/"
        DESTINATION "scripts"
        COMPONENT gamepad)

# Sunshine assets
install(DIRECTORY "${SUNSHINE_SOURCE_ASSETS_DIR}/windows/assets/"
        DESTINATION "${SUNSHINE_ASSETS_DIR}"
        COMPONENT assets)

# copy assets (excluding shaders) to build directory, for running without install
file(COPY "${SUNSHINE_SOURCE_ASSETS_DIR}/windows/assets/"
        DESTINATION "${CMAKE_BINARY_DIR}/assets"
        PATTERN "shaders" EXCLUDE)
# use junction for shaders directory
cmake_path(CONVERT "${SUNSHINE_SOURCE_ASSETS_DIR}/windows/assets/shaders"
        TO_NATIVE_PATH_LIST shaders_in_build_src_native)
cmake_path(CONVERT "${CMAKE_BINARY_DIR}/assets/shaders" TO_NATIVE_PATH_LIST shaders_in_build_dest_native)
execute_process(COMMAND cmd.exe /c mklink /J "${shaders_in_build_dest_native}" "${shaders_in_build_src_native}")

set(CPACK_PACKAGE_ICON "${CMAKE_SOURCE_DIR}\\\\pythia-host.ico")

# The name of the directory that will be created in C:/Program files/
set(CPACK_PACKAGE_INSTALL_DIRECTORY "${BRAND_NAME}")
# Fork: said outright, so that none of them is worked out from another name.
set(CPACK_PACKAGE_INSTALL_REGISTRY_KEY "${BRAND_TOKEN}")
set(CPACK_NSIS_DISPLAY_NAME "${BRAND_NAME}")
set(CPACK_NSIS_PACKAGE_NAME "${BRAND_NAME}")

# Setting components groups and dependencies
set(CPACK_COMPONENT_GROUP_CORE_EXPANDED true)

# sunshine binary
set(CPACK_COMPONENT_APPLICATION_DISPLAY_NAME "${BRAND_NAME}")
set(CPACK_COMPONENT_APPLICATION_DESCRIPTION "${BRAND_NAME} main application and required components.")
set(CPACK_COMPONENT_APPLICATION_GROUP "Core")
set(CPACK_COMPONENT_APPLICATION_REQUIRED true)
set(CPACK_COMPONENT_APPLICATION_DEPENDS assets)

# service auto-start script
set(CPACK_COMPONENT_AUTOSTART_DISPLAY_NAME "Launch on Startup")
set(CPACK_COMPONENT_AUTOSTART_DESCRIPTION "If enabled, launches ${BRAND_NAME} automatically on system startup.")
set(CPACK_COMPONENT_AUTOSTART_GROUP "Core")

# assets
set(CPACK_COMPONENT_ASSETS_DISPLAY_NAME "Required Assets")
set(CPACK_COMPONENT_ASSETS_DESCRIPTION "Shaders, default box art, and web UI.")
set(CPACK_COMPONENT_ASSETS_GROUP "Core")
set(CPACK_COMPONENT_ASSETS_REQUIRED true)

# drivers
set(CPACK_COMPONENT_SUDOVDA_DISPLAY_NAME "SudoVDA")
set(CPACK_COMPONENT_SUDOVDA_DESCRIPTION "Driver required for Virtual Display to function.")
set(CPACK_COMPONENT_SUDOVDA_GROUP "Drivers")

# Fork: the virtual Steam Controller's driver and the tray app
set(CPACK_COMPONENT_WINUHID_DISPLAY_NAME "Steam Controller driver")
set(CPACK_COMPONENT_WINUHID_DESCRIPTION "Lets a Steam Controller connected to the headset show up in Steam on this PC.")
set(CPACK_COMPONENT_WINUHID_GROUP "Drivers")
set(CPACK_COMPONENT_TRAY_DISPLAY_NAME "${BRAND_NAME} in the system tray")
set(CPACK_COMPONENT_TRAY_DESCRIPTION "Status, your devices and your Steam games. Sets up ${BRAND_NAME} the first time.")
set(CPACK_COMPONENT_TRAY_GROUP "Core")
set(CPACK_COMPONENT_TRAY_REQUIRED true)
set(CPACK_COMPONENT_SUDOVDA_REQUIRED true)

# audio tool
set(CPACK_COMPONENT_AUDIO_DISPLAY_NAME "audio-info")
set(CPACK_COMPONENT_AUDIO_DESCRIPTION "CLI tool providing information about sound devices.")
set(CPACK_COMPONENT_AUDIO_GROUP "Tools")

# display tool
set(CPACK_COMPONENT_DXGI_DISPLAY_NAME "dxgi-info")
set(CPACK_COMPONENT_DXGI_DESCRIPTION "CLI tool providing information about graphics cards and displays.")
set(CPACK_COMPONENT_DXGI_GROUP "Tools")

# firewall scripts
set(CPACK_COMPONENT_FIREWALL_DISPLAY_NAME "Add Firewall Exclusions")
set(CPACK_COMPONENT_FIREWALL_DESCRIPTION "Scripts to enable or disable firewall rules.")
set(CPACK_COMPONENT_FIREWALL_GROUP "Scripts")

# gamepad scripts
set(CPACK_COMPONENT_GAMEPAD_DISPLAY_NAME "Virtual Gamepad")
set(CPACK_COMPONENT_GAMEPAD_DESCRIPTION "Scripts to install and uninstall Virtual Gamepad.")
set(CPACK_COMPONENT_GAMEPAD_GROUP "Scripts")

# include specific packaging
include(${CMAKE_MODULE_PATH}/packaging/windows_nsis.cmake)
include(${CMAKE_MODULE_PATH}/packaging/windows_wix.cmake)
