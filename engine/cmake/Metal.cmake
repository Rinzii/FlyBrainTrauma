if (NOT APPLE)
    message(FATAL_ERROR "FBT_ENABLE_METAL requires macOS 27 and Xcode 27")
endif ()

set(FBT_METAL_CPP "" CACHE PATH "Extracted metal-cpp headers")
if (NOT FBT_METAL_CPP)
    include(FetchContent)
    FetchContent_Declare(metal_cpp
        URL https://codeload.github.com/apple/metal-cpp/tar.gz/8cdde68ae36a636c84cbb48ebcbc8f3b60251ea0
        URL_HASH SHA256=c2f3d57088cef7264feb68c9fc552ce46e269979360db9877b16e251af368a08)
    FetchContent_MakeAvailable(metal_cpp)
    set(FBT_METAL_CPP "${metal_cpp_SOURCE_DIR}")
endif ()

find_program(FBT_XCRUN xcrun REQUIRED)
set(FBT_KERNEL "${CMAKE_CURRENT_BINARY_DIR}/fbt_metal.inc")
add_custom_command(OUTPUT "${FBT_KERNEL}"
    COMMAND Python3::Interpreter -I -B "${FBT_EMBED}" "${FBT_XCRUN}" "${CMAKE_CURRENT_SOURCE_DIR}/src/sparse.metal" "${FBT_KERNEL}"
    DEPENDS "${FBT_EMBED}" src/sparse.metal src/sparse_kernel.hpp src/gpu_layout.hpp src/rng.hpp VERBATIM)

enable_language(OBJCXX)
set_source_files_properties(src/mps.mm PROPERTIES COMPILE_OPTIONS "-fobjc-arc")
target_sources(fbt PRIVATE src/metal_driver.cpp src/mps.mm "${FBT_KERNEL}")
target_include_directories(fbt SYSTEM PRIVATE "${FBT_METAL_CPP}")
target_compile_definitions(fbt PRIVATE FBT_ENABLE_METAL)
target_link_libraries(fbt PRIVATE "-framework Foundation" "-framework Metal" "-framework QuartzCore"
    "-framework MetalPerformanceShaders" "-framework MetalPerformanceShadersGraph")
