cmake_minimum_required(VERSION 3.28)

project(FlyBrainTrauma VERSION 0.1.8 LANGUAGES C CXX)

if (APPLE)
    set(CMAKE_OSX_DEPLOYMENT_TARGET "27.0")
endif ()

set(CMAKE_CXX_STANDARD 23)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)
set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

if (NOT CMAKE_CXX_COMPILER_ID MATCHES "Clang")
    message(FATAL_ERROR "FlyBrainTrauma builds with Clang on every platform. Found ${CMAKE_CXX_COMPILER_ID}.")
endif ()

if (WIN32)
    if (NOT CMAKE_CXX_COMPILER_FRONTEND_VARIANT STREQUAL "MSVC" OR NOT CMAKE_C_COMPILER_FRONTEND_VARIANT STREQUAL "MSVC")
        message(FATAL_ERROR "Use clang-cl for both C and C++ on Windows.")
    endif ()

    set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
    add_compile_definitions(_CRT_SECURE_NO_WARNINGS)
    add_compile_options("$<$<COMPILE_LANGUAGE:CXX>:/EHsc>" /Z7 /Brepro)
    add_link_options(/Brepro /DEBUG:FULL /OPT:REF /OPT:ICF /PDBALTPATH:%_PDB%)
endif ()

find_package(Python3 3.11 REQUIRED COMPONENTS Interpreter)
set(FBT_DEPENDENCIES "${CMAKE_CURRENT_BINARY_DIR}/dependencies")
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS
    tools/ci/bootstrap.py
    assets/dependencies/googletest.tar.gz
    assets/dependencies/benchmark.tar.gz
    assets/dependencies/metal-cpp.tar.gz)
execute_process(COMMAND "${Python3_EXECUTABLE}" -IB "${CMAKE_CURRENT_SOURCE_DIR}/tools/ci/bootstrap.py"
                        --dependencies "${FBT_DEPENDENCIES}"
                COMMAND_ERROR_IS_FATAL ANY)

include(FetchContent)
FetchContent_Declare(ccmath
    GIT_REPOSITORY https://github.com/Rinzii/ccmath.git
    GIT_TAG 9362664396d91b44cd6b1b9e368921fb5c857ecd
    EXCLUDE_FROM_ALL)
FetchContent_MakeAvailable(ccmath)

set(BUILD_GMOCK OFF)
set(INSTALL_GTEST OFF)
set(gtest_force_shared_crt ON)
add_subdirectory("${FBT_DEPENDENCIES}/googletest" third_party/googletest EXCLUDE_FROM_ALL SYSTEM)

set(BENCHMARK_ENABLE_TESTING OFF)
set(BENCHMARK_ENABLE_GTEST_TESTS OFF)
set(BENCHMARK_ENABLE_INSTALL OFF)
set(BENCHMARK_INSTALL_DOCS OFF)
set(BENCHMARK_INSTALL_TOOLS OFF)
set(BENCHMARK_ENABLE_WERROR OFF)
add_subdirectory("${FBT_DEPENDENCIES}/benchmark" third_party/benchmark EXCLUDE_FROM_ALL SYSTEM)

add_library(fbt_options INTERFACE)
target_compile_definitions(fbt_options INTERFACE CCM_CONFIG_DETERMINISTIC)
if (WIN32)
    target_compile_options(fbt_options INTERFACE /W4 /clang:-ffp-contract=off /clang:-fno-fast-math)
else ()
    target_compile_options(fbt_options INTERFACE -Wall -ffp-contract=off -fno-fast-math)
endif ()

target_compile_options(fbt_options INTERFACE
        -Wextra -Wpedantic -Wshadow -Wconversion -Wsign-conversion -Wold-style-cast)

include(CTest)

add_subdirectory(engine)
add_subdirectory(tools)

find_program(DOTNET_EXECUTABLE dotnet)
string(FIND "${CMAKE_CXX_FLAGS}" "-fsanitize" FBT_SANITIZER_AT)
if (CMAKE_OSX_ARCHITECTURES AND NOT CMAKE_OSX_ARCHITECTURES STREQUAL CMAKE_HOST_SYSTEM_PROCESSOR)
    message(STATUS "${CMAKE_OSX_ARCHITECTURES} build: dotnet cannot load it and the plugin tests are not registered")
elseif (NOT FBT_SANITIZER_AT EQUAL -1)
    message(STATUS "sanitizer build: dotnet cannot load it and the plugin tests are not registered")
elseif (DOTNET_EXECUTABLE)
    set(FBT_PLUGIN_TESTS "${PROJECT_SOURCE_DIR}/plugin/Tests/FlyBrainTrauma.Tests.csproj")
    add_test(NAME plugin_tests COMMAND "${DOTNET_EXECUTABLE}" test "${FBT_PLUGIN_TESTS}" --no-restore --filter "Process!=Fresh")
    add_test(NAME plugin_tests_fresh_process COMMAND "${DOTNET_EXECUTABLE}" test "${FBT_PLUGIN_TESTS}" --no-restore --filter "Process=Fresh")
    set_tests_properties(plugin_tests plugin_tests_fresh_process PROPERTIES ENVIRONMENT "FBT_LIBRARY=$<TARGET_FILE:fbt>;FBT_GRAPH=${PROJECT_SOURCE_DIR}/cache/malecns-v1.0.fbg" RESOURCE_LOCK plugin_build)
else ()
    message(STATUS "dotnet not found: the plugin tests are not registered")
endif ()
