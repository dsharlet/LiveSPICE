# The native part of the LiveSPICE VST3 plugin. See ../README.md for how to build it.
cmake_minimum_required(VERSION 3.25)

if(APPLE AND NOT CMAKE_OSX_ARCHITECTURES)
    # The .NET host library (nethost) is per architecture, build for the architecture of this machine by default.
    set(CMAKE_OSX_ARCHITECTURES "${CMAKE_HOST_SYSTEM_PROCESSOR}" CACHE STRING "")
endif()
set(CMAKE_OSX_DEPLOYMENT_TARGET "11.0" CACHE STRING "macOS deployment target")

project(LiveSPICEVst3 VERSION 1.0.0 LANGUAGES C CXX)
if(APPLE)
    enable_language(OBJC OBJCXX)
endif()

set(VST3_SDK_DIR "" CACHE PATH "Path to the VST3 SDK (https://github.com/steinbergmedia/vst3sdk)")
if(NOT EXISTS "${VST3_SDK_DIR}/CMakeLists.txt")
    message(FATAL_ERROR "Set VST3_SDK_DIR to the path of the VST3 SDK (git clone --recursive https://github.com/steinbergmedia/vst3sdk)")
endif()

# Only the SDK libraries are needed.
set(SMTG_ENABLE_VST3_PLUGIN_EXAMPLES OFF CACHE BOOL "" FORCE)
set(SMTG_ENABLE_VST3_HOSTING_EXAMPLES OFF CACHE BOOL "" FORCE)
set(SMTG_ENABLE_VSTGUI_SUPPORT ON CACHE BOOL "" FORCE)
set(SMTG_ENABLE_AUV2_BUILDS OFF CACHE BOOL "" FORCE)
set(SMTG_BUILD_UNIVERSAL_BINARY OFF CACHE BOOL "" FORCE)
set(SMTG_CREATE_PLUGIN_LINK OFF CACHE BOOL "" FORCE)
set(SMTG_RUN_VST_VALIDATOR OFF CACHE BOOL "" FORCE)
add_subdirectory(${VST3_SDK_DIR} ${PROJECT_BINARY_DIR}/vst3sdk)
smtg_enable_vst3_sdk()

# The .NET host library (nethost), from the .NET SDK's app host pack.
if(WIN32)
    set(DOTNET_RID_OS win)
elseif(APPLE)
    set(DOTNET_RID_OS osx)
else()
    set(DOTNET_RID_OS linux)
endif()
if(CMAKE_OSX_ARCHITECTURES MATCHES "arm64" OR CMAKE_SYSTEM_PROCESSOR MATCHES "^(arm64|aarch64|ARM64)$")
    set(DOTNET_RID ${DOTNET_RID_OS}-arm64)
else()
    set(DOTNET_RID ${DOTNET_RID_OS}-x64)
endif()
if(NOT NETHOST_DIR)
    find_program(DOTNET_EXE dotnet REQUIRED)
    get_filename_component(DOTNET_ROOT "${DOTNET_EXE}" REALPATH)
    get_filename_component(DOTNET_ROOT "${DOTNET_ROOT}" DIRECTORY)
    file(GLOB NETHOST_CANDIDATES "${DOTNET_ROOT}/packs/Microsoft.NETCore.App.Host.${DOTNET_RID}/8.*/runtimes/${DOTNET_RID}/native")
    list(SORT NETHOST_CANDIDATES COMPARE NATURAL ORDER DESCENDING)
    list(GET NETHOST_CANDIDATES 0 NETHOST_DIR)
endif()
set(NETHOST_DIR "${NETHOST_DIR}" CACHE PATH "Directory containing nethost.h and the nethost library")
message(STATUS "nethost: ${NETHOST_DIR}")

smtg_add_vst3plugin(LiveSPICE
    ${public_sdk_SOURCE_DIR}/source/vst/vstsinglecomponenteffect.cpp
    ${public_sdk_SOURCE_DIR}/source/vst/vstsinglecomponenteffect.h
    source/editor.cpp
    source/editor.h
    source/factory.cpp
    source/log.cpp
    source/log.h
    source/managedhost.cpp
    source/managedhost.h
    source/plugin.cpp
    source/plugin.h
    source/runahead.cpp
    source/runahead.h
    source/version.h
)
target_compile_features(LiveSPICE PRIVATE cxx_std_17)
target_include_directories(LiveSPICE PRIVATE ${NETHOST_DIR})
if(WIN32)
    target_link_libraries(LiveSPICE PRIVATE ${NETHOST_DIR}/libnethost.lib)
    target_compile_definitions(LiveSPICE PRIVATE NETHOST_USE_AS_STATIC)
else()
    target_link_libraries(LiveSPICE PRIVATE ${NETHOST_DIR}/libnethost.a)
endif()
target_link_libraries(LiveSPICE PRIVATE sdk vstgui_support)
if(APPLE)
    target_link_libraries(LiveSPICE PRIVATE "-framework AudioToolbox")
endif()

# The managed part of the plugin goes in Contents/Resources/managed of the bundle. This runs on every build (dotnet
# publish is incremental), so changes to the managed code are always picked up.
set(MANAGED_PROJECT ${CMAKE_CURRENT_SOURCE_DIR}/../Managed/LiveSPICEVst3.Managed.csproj)
set(BUNDLE_COMMANDS
    COMMAND dotnet publish ${MANAGED_PROJECT} -c Release -o $<TARGET_FILE_DIR:LiveSPICE>/../Resources/managed)
if(APPLE)
    # Sign the whole bundle (ad hoc) after adding the managed files, so the bundle's signature is valid.
    list(APPEND BUNDLE_COMMANDS COMMAND codesign --force --sign - $<TARGET_BUNDLE_DIR:LiveSPICE>)
endif()
add_custom_target(LiveSPICE_bundle ALL
    ${BUNDLE_COMMANDS}
    COMMENT "Adding the managed plugin to the bundle"
    VERBATIM
)
add_dependencies(LiveSPICE_bundle LiveSPICE)
