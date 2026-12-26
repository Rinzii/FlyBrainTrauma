if (NOT APPLE)
    message(FATAL_ERROR "FBT_ENABLE_METAL requires macOS 27 and Xcode 27")
endif ()

set(FBT_METAL_CPP "" CACHE PATH "Extracted metal-cpp headers")
if (NOT FBT_METAL_CPP)
    set(FBT_METAL_CPP "${FBT_DEPENDENCIES}/metal-cpp")
endif ()

find_program(FBT_XCRUN xcrun REQUIRED)
set(FBT_KERNEL "${CMAKE_CURRENT_BINARY_DIR}/fbt_metal.inc")
add_custom_command(OUTPUT "${FBT_KERNEL}"
    COMMAND Python3::Interpreter -I -B "${FBT_EMBED}" "${FBT_XCRUN}" "${CMAKE_CURRENT_SOURCE_DIR}/src/sparse.metal" "${FBT_KERNEL}"
    DEPENDS "${FBT_EMBED}" src/sparse.metal src/sparse_kernel.hpp src/gpu_layout.hpp src/neuron.hpp src/rng.hpp VERBATIM)

enable_language(OBJCXX)
set_source_files_properties(src/mps.mm PROPERTIES COMPILE_OPTIONS "-fobjc-arc")
target_sources(fbt PRIVATE src/metal_driver.cpp src/mps.mm "${FBT_KERNEL}")
target_include_directories(fbt SYSTEM PRIVATE "${FBT_METAL_CPP}")
target_compile_definitions(fbt PRIVATE FBT_ENABLE_METAL)
target_link_libraries(fbt PRIVATE "-framework Foundation" "-framework Metal" "-framework QuartzCore"
    "-framework MetalPerformanceShaders" "-framework MetalPerformanceShadersGraph")
