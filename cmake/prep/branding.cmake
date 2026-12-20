# The product's names, all of them, in one place (fork).
#
# Everything a person can see or find on their PC is called Pythia Host: the installer, the
# programs, the service, the folders, the settings files. The source keeps Apollo's and
# Sunshine's own identifiers (targets, namespaces, file names in this repository), and keeps
# every name another program looks up: driver ids, the streaming protocol's constants, the
# keys inside the settings file, the SUNSHINE_ and APOLLO_ variables handed to launched commands.
#
# The C++ source reads these from the generated branding.h, the install scripts have them
# filled in when they are copied into the build, and the installer takes them from here.

set(BRAND_NAME "Pythia Host")                # as read: windows, installer, Start menu, service
set(BRAND_TOKEN "PythiaHost")                # as one word: registry keys, window classes
set(BRAND_EXE "PythiaHost")                  # PythiaHost.exe
set(BRAND_SERVICE_EXE "PythiaHostService")   # tools/PythiaHostService.exe
set(BRAND_SERVICE_NAME "PythiaHostService")  # the Windows service
set(BRAND_FILE_STEM "pythia-host")           # pythia-host.conf, pythia-host.log, pythia-host-state.json
set(BRAND_DATA_DIR "Pythia Host")            # under %ProgramData%, %LOCALAPPDATA% and %TEMP%
set(BRAND_FIREWALL_RULE "Pythia Host")
set(BRAND_TRAY_EXE "PythiaHostTray")          # tray/PythiaHostTray.exe; the tray's own names are in tray/ApolloTray/Brand.cs
set(BRAND_RUN_VALUE "Pythia Host")           # the tray's autostart entry, as Brand.cs has it
set(BRAND_VENDOR "Pythia")
set(BRAND_VERSION "0.1.0")                   # Pythia Host's own version: the programs, the installer, Windows' list of apps
set(BRAND_WEBSITE "https://github.com/RogerSquare/Apollo")
set(BRAND_ISSUE_URL "https://github.com/RogerSquare/Apollo/issues")

# What an install from before the rename used. Only ever read, to move such an install across
# or to keep a program that still uses the old name working.
set(BRAND_LEGACY_SERVICE_NAME "ApolloService")
set(BRAND_LEGACY_FIREWALL_RULE "Apollo")
set(BRAND_LEGACY_FILE_STEM "sunshine")       # sunshine.conf, sunshine.log, sunshine_state.json
set(BRAND_LEGACY_TOKEN_DIR "ApolloFork")     # %ProgramData%\ApolloFork\api.token

# The version, unless the build gives one of its own (a release build does). Without either the
# tree would call itself 0.0.0.<commit>, which is what the first installer showed in Windows.
if(NOT DEFINED ENV{BUILD_VERSION} OR "$ENV{BUILD_VERSION}" STREQUAL "")
    set(ENV{BRANCH} "main")
    set(ENV{BUILD_VERSION} "${BRAND_VERSION}")
endif()

configure_file("${CMAKE_SOURCE_DIR}/src/branding.h.in" "${CMAKE_BINARY_DIR}/generated/branding.h" @ONLY)
include_directories("${CMAKE_BINARY_DIR}/generated")

# Copies a folder of install scripts into the build with the names filled in, and gives back
# where they went. Only @NAME@ is replaced, so a script's own %VARIABLES% and "@echo off" stay.
function(brand_configure_scripts source_dir out_var)
    get_filename_component(group "${source_dir}" NAME)
    set(dest "${CMAKE_BINARY_DIR}/branded-scripts/${group}")
    file(GLOB scripts "${source_dir}/*")
    foreach(script ${scripts})
        get_filename_component(name "${script}" NAME)
        configure_file("${script}" "${dest}/${name}" @ONLY NEWLINE_STYLE CRLF)
    endforeach()
    set(${out_var} "${dest}/" PARENT_SCOPE)
endfunction()
