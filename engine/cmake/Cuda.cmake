find_program(FBT_CUDA_COMPILER NAMES clang++ REQUIRED)
set(FBT_CUDA_KERNEL "${CMAKE_CURRENT_BINARY_DIR}/fbt_cuda.inc")
add_custom_command(OUTPUT "${FBT_CUDA_KERNEL}"
    COMMAND Python3::Interpreter -I -B "${FBT_EMBED}" "${FBT_CUDA_COMPILER}" "${CMAKE_CURRENT_SOURCE_DIR}/src/sparse.cuda" "${FBT_CUDA_KERNEL}"
    DEPENDS "${FBT_EMBED}" src/sparse.cuda src/sparse_kernel.hpp src/gpu_layout.hpp src/neuron.hpp src/rng.hpp VERBATIM)

target_sources(fbt PRIVATE src/cuda_driver.cpp "${FBT_CUDA_KERNEL}")
target_compile_definitions(fbt PRIVATE FBT_ENABLE_CUDA)
target_link_libraries(fbt PRIVATE ${CMAKE_DL_LIBS})
