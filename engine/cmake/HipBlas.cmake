include(FetchContent)

FetchContent_Declare(hipblas_headers
    URL https://codeload.github.com/ROCm/hipBLAS/tar.gz/refs/tags/rocm-6.4.2
    URL_HASH SHA256=f56035ecb60c5244f27fd4b5f5298096212fa301689615bdce833b83bf3da733
    SOURCE_SUBDIR library/include)
FetchContent_Declare(hipblas_common_headers
    URL https://codeload.github.com/ROCm/hipBLAS-common/tar.gz/refs/tags/rocm-6.4.2
    URL_HASH SHA256=2212ebede73269864d5303fec94f4d0774c196f68dc9afe50af4014f82f1e073
    SOURCE_SUBDIR library/include)
FetchContent_MakeAvailable(hipblas_headers hipblas_common_headers)

set(hipblas_VERSION_MAJOR 2)
set(hipblas_VERSION_MINOR 4)
set(hipblas_VERSION_PATCH 0)
set(hipblas_VERSION_TWEAK 0)
set(FBT_BLAS_INCLUDE "${CMAKE_CURRENT_BINARY_DIR}/rocm")
configure_file("${hipblas_headers_SOURCE_DIR}/library/include/hipblas-version.h.in"
    "${FBT_BLAS_INCLUDE}/hipblas/hipblas-version.h" @ONLY)
configure_file("${hipblas_headers_SOURCE_DIR}/library/include/hipblas.h"
    "${FBT_BLAS_INCLUDE}/hipblas/hipblas.h" COPYONLY)
configure_file("${hipblas_common_headers_SOURCE_DIR}/library/include/hipblas-common.h"
    "${FBT_BLAS_INCLUDE}/hipblas-common/hipblas-common.h" COPYONLY)
file(GENERATE OUTPUT "${FBT_BLAS_INCLUDE}/hipblas/hipblas-export.h" CONTENT "#define HIPBLAS_EXPORT\n")
target_include_directories(fbt SYSTEM PRIVATE "${FBT_BLAS_INCLUDE}")
target_sources(fbt PRIVATE src/hip_blas.cpp)
