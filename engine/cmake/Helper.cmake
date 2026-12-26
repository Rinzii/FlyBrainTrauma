set(FBT_HELPER_PROXY src/helper_engine.cpp src/helper_link.cpp src/helper_serve.cpp)
target_sources(fbt PRIVATE ${FBT_HELPER_PROXY})
target_compile_definitions(fbt PRIVATE FBT_NATIVE_HELPER)

get_target_property(FBT_CORE_SOURCES fbt_core SOURCES)
add_executable(fbt_helper src/helper_main.cpp src/helper_serve.cpp src/runtime.cpp src/activity.cpp src/gpu_driver.cpp ${FBT_CORE_SOURCES})
set_target_properties(fbt_helper PROPERTIES OSX_ARCHITECTURES arm64)
target_include_directories(fbt_helper PRIVATE include src vendor "${CMAKE_CURRENT_BINARY_DIR}")
target_compile_definitions(fbt_helper PRIVATE FBT_BUILD_ID=0x${FBT_BUILD_ID}ull)
target_link_libraries(fbt_helper PRIVATE ccmath::ccmath fbt_options)
if (FBT_ENABLE_METAL)
    target_sources(fbt_helper PRIVATE src/metal_driver.cpp src/mps.mm "${FBT_KERNEL}")
    target_include_directories(fbt_helper SYSTEM PRIVATE "${FBT_METAL_CPP}")
    target_compile_definitions(fbt_helper PRIVATE FBT_ENABLE_METAL)
    target_link_libraries(fbt_helper PRIVATE "-framework Foundation" "-framework Metal" "-framework QuartzCore"
        "-framework MetalPerformanceShaders" "-framework MetalPerformanceShadersGraph")
endif ()

add_dependencies(fbt fbt_helper)

add_executable(fbt_helper_tests tests/data_main.cpp tests/data_helper.cpp ${FBT_RUNTIME} ${FBT_HELPER_PROXY})
target_compile_definitions(fbt_helper_tests PRIVATE FBT_BUILDING_LIBRARY FBT_NATIVE_HELPER FBT_BUILD_ID=0x${FBT_BUILD_ID}ull
    FBT_HELPER_PATH="$<TARGET_FILE:fbt_helper>")
target_include_directories(fbt_helper_tests PRIVATE tests)
target_link_libraries(fbt_helper_tests PRIVATE fbt_core gtest)
add_dependencies(fbt_helper_tests fbt_helper)
gtest_discover_tests(fbt_helper_tests EXTRA_ARGS "${FBT_GRAPH_PATH}" PROPERTIES LABELS data TIMEOUT 120)
