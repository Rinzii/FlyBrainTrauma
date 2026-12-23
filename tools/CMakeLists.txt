find_package(ZLIB)
if (ZLIB_FOUND)
    add_executable(fbt_convert convert/fbt_convert.cpp)
    target_link_libraries(fbt_convert PRIVATE fbt_core ZLIB::ZLIB)
else ()
    message(STATUS "zlib not found: fbt_convert is not built here. Convert on a machine that has zlib and copy the .fbg file.")
endif ()

add_executable(fbt_bench bench/fbt_bench.cpp)
target_link_libraries(fbt_bench PRIVATE fbt_core benchmark::benchmark)

add_executable(fbt_bench_scalar EXCLUDE_FROM_ALL bench/fbt_bench.cpp ../engine/tests/reference/network.cpp)
target_compile_definitions(fbt_bench_scalar PRIVATE FBT_SCALAR_REFERENCE)
target_include_directories(fbt_bench_scalar PRIVATE ../engine/tests)
target_link_libraries(fbt_bench_scalar PRIVATE fbt_core benchmark::benchmark)

add_executable(fbt_saturation EXCLUDE_FROM_ALL bench/fbt_saturation.cpp)
target_link_libraries(fbt_saturation PRIVATE fbt_core)

add_executable(fbt_scale bench/fbt_scale.cpp)
target_link_libraries(fbt_scale PRIVATE fbt fbt_core)
add_executable(fbt_replay bench/fbt_replay.cpp)
target_link_libraries(fbt_replay PRIVATE fbt fbt_core)

add_executable(fbt_validate bench/fbt_validate.cpp)
target_link_libraries(fbt_validate PRIVATE fbt fbt_core)
add_test(NAME fbt_auto COMMAND fbt_validate "${FBT_GRAPH_PATH}" --auto --learning)
set_tests_properties(fbt_auto PROPERTIES LABELS data)
if (WIN32)
    target_link_libraries(fbt_validate PRIVATE psapi)
    add_custom_target(fbt_tools_runtime
        COMMAND ${CMAKE_COMMAND} -E make_directory "$<TARGET_FILE_DIR:fbt_validate>"
        COMMAND ${CMAKE_COMMAND} -E copy_if_different "$<TARGET_FILE:fbt>" "$<TARGET_FILE_DIR:fbt_validate>"
        DEPENDS fbt VERBATIM)
    foreach (tool IN ITEMS fbt_validate fbt_scale fbt_replay)
        add_dependencies(${tool} fbt_tools_runtime)
    endforeach ()
endif ()

add_executable(fbt_activity EXCLUDE_FROM_ALL bench/fbt_activity.cpp)
target_link_libraries(fbt_activity PRIVATE fbt_core)
if (WIN32)
    target_link_libraries(fbt_scale PRIVATE psapi)
endif ()

add_executable(fbt_scenario scenario/fbt_scenario.cpp)
target_link_libraries(fbt_scenario PRIVATE fbt_core)

add_executable(fbt_approach approach/fbt_approach.cpp)
target_link_libraries(fbt_approach PRIVATE fbt_core)

find_package(Python3 COMPONENTS Interpreter)
if (Python3_Interpreter_FOUND)
    add_test(NAME package_script COMMAND Python3::Interpreter -I -B "${CMAKE_CURRENT_SOURCE_DIR}/scripts/test_package.py")
endif ()
