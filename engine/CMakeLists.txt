add_library(fbt_core STATIC
    src/graph.cpp
    src/population.cpp
    src/network.cpp
    src/plasticity.cpp
    src/checkpoint.cpp
    src/gpu_batch.cpp
    src/scenario.cpp
    src/looming.cpp
    src/decoder.cpp
    src/brain.cpp)
target_include_directories(fbt_core PUBLIC include src vendor)
target_link_libraries(fbt_core PUBLIC ccmath::ccmath fbt_options)
set_target_properties(fbt_core PROPERTIES POSITION_INDEPENDENT_CODE ON CXX_VISIBILITY_PRESET hidden VISIBILITY_INLINES_HIDDEN ON)

# The library checks the helper's build ID before they exchange engine records.
file(GLOB_RECURSE FBT_BUILD_INPUTS "${CMAKE_CURRENT_SOURCE_DIR}/src/*" "${CMAKE_CURRENT_SOURCE_DIR}/include/*" "${CMAKE_CURRENT_SOURCE_DIR}/vendor/*")
list(SORT FBT_BUILD_INPUTS)
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS ${FBT_BUILD_INPUTS})
set(FBT_BUILD_TEXT "")
foreach (input IN LISTS FBT_BUILD_INPUTS)
    file(SHA256 "${input}" input_hash)
    string(APPEND FBT_BUILD_TEXT "${input_hash}")
endforeach ()
option(FBT_ENABLE_HIP "Include the gfx1030 backend on Windows or Linux x64" OFF)
option(FBT_ENABLE_CUDA "Include the NVIDIA backend on Windows or Linux x64" OFF)
option(FBT_ENABLE_METAL "Include the Metal 4 backend on macOS 27" ${APPLE})
if (FBT_ENABLE_HIP)
    string(APPEND FBT_BUILD_TEXT "HIP")
elseif (FBT_ENABLE_METAL)
    string(APPEND FBT_BUILD_TEXT "Metal4")
endif ()
if (FBT_ENABLE_CUDA)
    string(APPEND FBT_BUILD_TEXT "CUDA")
endif ()
string(SHA256 FBT_BUILD_HASH "${FBT_BUILD_TEXT}")
string(SUBSTRING "${FBT_BUILD_HASH}" 0 16 FBT_BUILD_ID)

set(FBT_RUNTIME src/runtime.cpp src/abi.cpp src/activity.cpp src/gpu_driver.cpp)
add_library(fbt SHARED ${FBT_RUNTIME})
if (WIN32)
    set_target_properties(fbt PROPERTIES PREFIX "")
endif ()

if (FBT_ENABLE_METAL OR FBT_ENABLE_HIP OR FBT_ENABLE_CUDA)
    find_package(Python3 REQUIRED COMPONENTS Interpreter)
    set(FBT_EMBED "${PROJECT_SOURCE_DIR}/tools/scripts/build_kernel.py")
    target_include_directories(fbt PRIVATE "${CMAKE_CURRENT_BINARY_DIR}")
endif ()

if (FBT_ENABLE_HIP OR FBT_ENABLE_CUDA)
    string(TOLOWER "${CMAKE_SYSTEM_PROCESSOR}" FBT_PROCESSOR)
    if (NOT (WIN32 OR CMAKE_SYSTEM_NAME STREQUAL "Linux") OR NOT CMAKE_SIZEOF_VOID_P EQUAL 8 OR NOT (FBT_PROCESSOR STREQUAL "amd64" OR FBT_PROCESSOR STREQUAL "x86_64"))
        message(FATAL_ERROR "FBT_ENABLE_HIP and FBT_ENABLE_CUDA require Windows or Linux x64")
    endif ()
endif ()

if (FBT_ENABLE_HIP)
    set(FBT_HIP_ROOT "$ENV{HIP_PATH}")
    if (NOT FBT_HIP_ROOT AND CMAKE_SYSTEM_NAME STREQUAL "Linux")
        set(FBT_HIP_ROOT "$ENV{ROCM_PATH}")
        if (NOT FBT_HIP_ROOT)
            set(FBT_HIP_ROOT "/opt/rocm")
        endif ()
    endif ()
    find_program(FBT_HIP_COMPILER NAMES clang++ HINTS "${FBT_HIP_ROOT}/llvm/bin" "${FBT_HIP_ROOT}/bin" REQUIRED)
    set(FBT_HIP_HEADERS "${FBT_HIP_ROOT}/include" CACHE STRING "HIP 6.4 runtime header directories")
    set(FBT_KERNEL "${CMAKE_CURRENT_BINARY_DIR}/fbt_kernel.inc")
    add_custom_command(OUTPUT "${FBT_KERNEL}"
        COMMAND Python3::Interpreter -I -B "${FBT_EMBED}" "${FBT_HIP_COMPILER}" "${CMAKE_CURRENT_SOURCE_DIR}/src/sparse.hip" "${FBT_KERNEL}"
        DEPENDS "${FBT_EMBED}" src/sparse.hip src/sparse_kernel.hpp src/gpu_layout.hpp src/neuron.hpp src/rng.hpp VERBATIM)
    target_sources(fbt PRIVATE src/hip_driver.cpp "${FBT_KERNEL}")
    target_include_directories(fbt SYSTEM PRIVATE ${FBT_HIP_HEADERS})
    target_compile_definitions(fbt PRIVATE FBT_ENABLE_HIP __HIP_PLATFORM_AMD__)
    target_link_libraries(fbt PRIVATE ${CMAKE_DL_LIBS})
    include(cmake/HipBlas.cmake)
endif ()

if (FBT_ENABLE_CUDA)
    include(cmake/Cuda.cmake)
endif ()

if (FBT_ENABLE_METAL)
    include(cmake/Metal.cmake)
endif ()

target_link_libraries(fbt PRIVATE fbt_core)
target_compile_definitions(fbt PRIVATE FBT_BUILDING_LIBRARY FBT_BUILD_ID=0x${FBT_BUILD_ID}ull)
set_target_properties(fbt PROPERTIES CXX_VISIBILITY_PRESET hidden VISIBILITY_INLINES_HIDDEN ON)
if (APPLE)
    target_link_options(fbt PRIVATE "LINKER:-exported_symbols_list,${CMAKE_CURRENT_SOURCE_DIR}/src/fbt.exports")
    set_property(TARGET fbt APPEND PROPERTY LINK_DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/src/fbt.exports")
elseif (CMAKE_SYSTEM_NAME STREQUAL "Linux")
    set(FBT_EXPORTS "${CMAKE_CURRENT_BINARY_DIR}/fbt.map")
    file(GENERATE OUTPUT "${FBT_EXPORTS}" CONTENT "{ global: fbt_*; local: *; };\n")
    target_link_options(fbt PRIVATE "LINKER:--version-script=${FBT_EXPORTS}")
    set_property(TARGET fbt APPEND PROPERTY LINK_DEPENDS "${FBT_EXPORTS}")
endif ()

set(FBT_GRAPH_PATH "${PROJECT_SOURCE_DIR}/cache/malecns-v1.0.fbg" CACHE FILEPATH "Converted graph for the data tests")
include(GoogleTest)

if (APPLE AND CMAKE_OSX_ARCHITECTURES STREQUAL "x86_64")
    include(cmake/Helper.cmake)
endif ()

add_executable(fbt_unit_tests
    tests/test_constants.cpp
    tests/test_graph.cpp
    tests/test_population.cpp
    tests/test_network.cpp
    tests/test_scenario.cpp
    tests/test_looming.cpp
    tests/test_decoder.cpp
    tests/test_brain.cpp
    tests/test_allocation.cpp
    tests/test_amx.cpp)
target_include_directories(fbt_unit_tests PRIVATE tests)
target_link_libraries(fbt_unit_tests PRIVATE fbt_core gtest_main)
gtest_discover_tests(fbt_unit_tests)

add_executable(fbt_abi_tests tests/test_abi.cpp tests/abi_c_view.c)
set_target_properties(fbt_abi_tests PROPERTIES C_STANDARD 11 C_STANDARD_REQUIRED ON C_EXTENSIONS OFF)
target_include_directories(fbt_abi_tests PRIVATE tests)
target_link_libraries(fbt_abi_tests PRIVATE fbt fbt_core gtest_main)
gtest_discover_tests(fbt_abi_tests)

if (NOT WIN32)
    find_package(Python3 REQUIRED COMPONENTS Interpreter)
    add_test(NAME fbt_exports COMMAND Python3::Interpreter -I "${PROJECT_SOURCE_DIR}/tools/scripts/check_exports.py" $<TARGET_FILE:fbt> "${CMAKE_CURRENT_SOURCE_DIR}/include/fbt.h")
endif ()

add_executable(fbt_worker_tests tests/data_main.cpp tests/data_worker.cpp ${FBT_RUNTIME})
target_compile_definitions(fbt_worker_tests PRIVATE FBT_BUILDING_LIBRARY FBT_WORKER_TESTS FBT_BUILD_ID=0x${FBT_BUILD_ID}ull)
target_include_directories(fbt_worker_tests PRIVATE tests)
target_link_libraries(fbt_worker_tests PRIVATE fbt_core gtest)
gtest_discover_tests(fbt_worker_tests EXTRA_ARGS "${FBT_GRAPH_PATH}" PROPERTIES LABELS data TIMEOUT 60)

add_executable(fbt_data_tests
    tests/data_main.cpp
    tests/data_graph_counts.cpp
    tests/data_populations.cpp
    tests/data_e9.cpp
    tests/data_brain.cpp
    tests/data_learning.cpp
    tests/data_gpu.cpp
    tests/reference/network.cpp
    tests/data_equivalence.cpp
    tests/test_pool.cpp
    tests/data_abi.cpp)
if (WIN32)
    set_source_files_properties(tests/reference/network.cpp PROPERTIES COMPILE_OPTIONS "/Od;/clang:-ffp-model=strict")
else ()
    set_source_files_properties(tests/reference/network.cpp PROPERTIES COMPILE_OPTIONS "-O0;-ffp-model=strict")
endif ()

target_include_directories(fbt_data_tests PRIVATE tests)
target_link_libraries(fbt_data_tests PRIVATE fbt fbt_core gtest)
gtest_discover_tests(fbt_data_tests EXTRA_ARGS "${FBT_GRAPH_PATH}" PROPERTIES LABELS data)
