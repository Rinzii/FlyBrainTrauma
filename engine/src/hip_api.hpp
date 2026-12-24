#pragma once
#include "gpu_batch.hpp"
#if defined(_WIN32)
    #define WIN32_LEAN_AND_MEAN
    #define NOMINMAX
    #include <windows.h>
#else
    #include <dlfcn.h>
#endif
#define __HIP_DISABLE_CPP_FUNCTIONS__
#include <atomic>
#include <bit>
#include <cstdlib>
#include <filesystem>
#include <hip/hip_runtime_api.h>
#include <stdexcept>
#include <string>
#include <string_view>
namespace fbt::gpu::hip
{
    enum class Library
    {
        hip,
        blas
    };
#if defined(_WIN32)
    inline HMODULE load(Library kind)
    {
        const auto *library = kind == Library::hip ? L"amdhip64_6.dll" : L"hipblas.dll";
        if (const auto *sdk = _wgetenv(L"HIP_PATH"))
        {
            const auto path = std::filesystem::path(sdk) / L"bin" / library;
            if (path.is_absolute())
            {
                if (auto handle = LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32))
                {
                    return handle;
                }
            }
        }
        return LoadLibraryExW(library, nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    }
#else
    inline void *load(Library kind)
    {
        constexpr auto flags = RTLD_NOW | RTLD_LOCAL;
        const auto *library  = kind == Library::hip ? "libamdhip64.so.6" : "libhipblas.so.2";
        for (const char *variable: {"HIP_PATH", "ROCM_PATH"})
        {
            const char *sdk = std::getenv(variable);
            if (sdk && std::filesystem::path(sdk).is_absolute())
            {
                const auto path = std::filesystem::path(sdk) / "lib" / library;
                if (auto *handle = dlopen(path.c_str(), flags))
                {
                    return handle;
                }
            }
        }
        if (auto *handle = dlopen(library, flags))
        {
            return handle;
        }
        const auto path = std::filesystem::path("/opt/rocm/lib") / library;
        return dlopen(path.c_str(), flags);
    }
#endif
    struct Module
    {
        decltype(load(Library::hip)) handle;
        explicit Module(Library kind = Library::hip) : handle(load(kind)) {}
        Module(const Module &)            = delete;
        Module &operator=(const Module &) = delete;
        ~Module()
        {
            if (handle)
            {
#if defined(_WIN32)
                FreeLibrary(handle);
#else
                dlclose(handle);
#endif
            }
        }
        template<class Function>
        Function resolve(const char *symbol)
        {
#if defined(_WIN32)
            const auto address = handle ? GetProcAddress(handle, symbol) : nullptr;
#else
            const auto address = handle ? dlsym(handle, symbol) : nullptr;
#endif
            if (!address)
            {
                throw std::runtime_error(symbol);
            }
            return std::bit_cast<Function>(address);
        }
    };
    struct Api
    {
        Module dll;
#define FBT_SYMBOL(name) decltype(&::name) name = dll.resolve<decltype(&::name)>(#name)
        FBT_SYMBOL(hipGetDeviceCount);
        FBT_SYMBOL(hipGetDevicePropertiesR0600);
        FBT_SYMBOL(hipGetDevice);
        FBT_SYMBOL(hipSetDevice);
        FBT_SYMBOL(hipModuleLoadData);
        FBT_SYMBOL(hipModuleGetFunction);
        FBT_SYMBOL(hipModuleLaunchKernel);
        FBT_SYMBOL(hipModuleUnload);
        FBT_SYMBOL(hipStreamBeginCapture);
        FBT_SYMBOL(hipStreamEndCapture);
        FBT_SYMBOL(hipGraphDestroy);
        FBT_SYMBOL(hipGraphInstantiate);
        FBT_SYMBOL(hipGraphExecDestroy);
        FBT_SYMBOL(hipGraphLaunch);
        FBT_SYMBOL(hipStreamCreateWithFlags);
        FBT_SYMBOL(hipStreamDestroy);
        FBT_SYMBOL(hipStreamSynchronize);
        FBT_SYMBOL(hipEventCreateWithFlags);
        FBT_SYMBOL(hipEventDestroy);
        FBT_SYMBOL(hipEventRecord);
        FBT_SYMBOL(hipEventSynchronize);
        FBT_SYMBOL(hipEventElapsedTime);
        FBT_SYMBOL(hipMemGetInfo);
        FBT_SYMBOL(hipMalloc);
        FBT_SYMBOL(hipFree);
        FBT_SYMBOL(hipHostMalloc);
        FBT_SYMBOL(hipHostFree);
        FBT_SYMBOL(hipMemcpy);
        FBT_SYMBOL(hipMemcpyAsync);
#undef FBT_SYMBOL
        int index                        = -1;
        std::atomic<std::uint64_t> bytes = 0;
    };
    inline void check(hipError_t status)
    {
        if (status == hipErrorOutOfMemory)
        {
            throw std::bad_alloc();
        }
        if (status != hipSuccess)
        {
            throw std::runtime_error("HIP error " + std::to_string(static_cast<int>(status)));
        }
    }
    inline hipDeviceProp_t select(Api &api)
    {
        int count = 0;
        check(api.hipGetDeviceCount(&count));
        hipDeviceProp_t properties{};
        for (int i = 0; i < count; ++i)
        {
            if (api.hipGetDevicePropertiesR0600(&properties, i) != hipSuccess)
            {
                continue;
            }
            const std::string_view arch(properties.gcnArchName);
            if (arch.substr(0, arch.find(':')) == "gfx1030" && properties.warpSize == 32)
            {
                api.index = i;
                break;
            }
        }
        if (api.index < 0)
        {
            throw std::runtime_error("no supported device");
        }
        check(api.hipSetDevice(api.index));
        return properties;
    }
    inline Allocation allocate(const std::shared_ptr<Api> &api, std::size_t bytes, bool host)
    {
        check(api->hipSetDevice(api->index));
        void *address = nullptr;
        check(host ? api->hipHostMalloc(&address, bytes, hipHostMallocDefault) : api->hipMalloc(&address, bytes));
        if (!host)
        {
            api->bytes.fetch_add(bytes);
        }
        return {{address,
            [api, bytes, host](void *ptr)
            {
                static_cast<void>(api->hipSetDevice(api->index));
                if (host)
                {
                    static_cast<void>(api->hipHostFree(ptr));
                }
                else
                {
                    static_cast<void>(api->hipFree(ptr));
                    api->bytes.fetch_sub(bytes);
                }
            }}};
    }
}
