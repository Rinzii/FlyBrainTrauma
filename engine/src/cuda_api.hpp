#pragma once

#include "gpu_batch.hpp"

#if defined(_WIN32)
    #define WIN32_LEAN_AND_MEAN
    #define NOMINMAX
    #include <windows.h>
#else
    #include <dlfcn.h>
#endif

#include <atomic>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <memory>
#include <new>
#include <stdexcept>
#include <string>

namespace fbt::gpu::cuda
{
    using Status   = int;
    using Device   = int;
    using Address  = std::uintptr_t;
    using Context  = struct CUctx_st *;
    using Program  = struct CUmod_st *;
    using Function = struct CUfunc_st *;
    using Stream   = struct CUstream_st *;
    using Event    = struct CUevent_st *;

    constexpr Status success               = 0;
    constexpr Status out_of_memory         = 2;
    constexpr int compute_capability_major = 75;
    constexpr int oldest_capability        = 6;
    constexpr unsigned context_blocks      = 4;
    constexpr unsigned stream_non_blocking = 1;
    constexpr unsigned event_blocks        = 1;

    static_assert(sizeof(Address) == 8);

    class Library
    {
    public:
        Library()                           = default;
        Library(const Library &)            = delete;
        Library &operator=(const Library &) = delete;

        ~Library()
        {
            if (m_handle)
            {
#if defined(_WIN32)
                FreeLibrary(m_handle);
#else
                dlclose(m_handle);
#endif
            }
        }

        template<class Pointer>
        Pointer resolve(const char *symbol) const
        {
#if defined(_WIN32)
            const auto address = m_handle ? GetProcAddress(m_handle, symbol) : nullptr;
#else
            const auto address = m_handle ? dlsym(m_handle, symbol) : nullptr;
#endif
            if (!address)
            {
                throw std::runtime_error(symbol);
            }

            return std::bit_cast<Pointer>(address);
        }

    private:
#if defined(_WIN32)
        HMODULE m_handle = LoadLibraryExW(L"nvcuda.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
#else
        void *m_handle = dlopen("libcuda.so.1", RTLD_NOW | RTLD_LOCAL);
#endif
    };

    struct Api
    {
        Library driver;

#define FBT_SYMBOL(name, ...) Status (*name)(__VA_ARGS__) = driver.resolve<Status (*)(__VA_ARGS__)>(#name)
        FBT_SYMBOL(cuInit, unsigned);
        FBT_SYMBOL(cuDeviceGetCount, int *);
        FBT_SYMBOL(cuDeviceGet, Device *, int);
        FBT_SYMBOL(cuDeviceGetName, char *, int, Device);
        FBT_SYMBOL(cuDeviceGetAttribute, int *, int, Device);
        FBT_SYMBOL(cuDevicePrimaryCtxSetFlags_v2, Device, unsigned);
        FBT_SYMBOL(cuDevicePrimaryCtxRetain, Context *, Device);
        FBT_SYMBOL(cuDevicePrimaryCtxRelease_v2, Device);
        FBT_SYMBOL(cuCtxSetCurrent, Context);
        FBT_SYMBOL(cuModuleLoadData, Program *, const void *);
        FBT_SYMBOL(cuModuleGetFunction, Function *, Program, const char *);
        FBT_SYMBOL(cuModuleUnload, Program);
        FBT_SYMBOL(cuLaunchKernel, Function, unsigned, unsigned, unsigned, unsigned, unsigned, unsigned, unsigned, Stream, void **, void **);
        FBT_SYMBOL(cuStreamCreate, Stream *, unsigned);
        FBT_SYMBOL(cuStreamSynchronize, Stream);
        FBT_SYMBOL(cuStreamDestroy_v2, Stream);
        FBT_SYMBOL(cuEventCreate, Event *, unsigned);
        FBT_SYMBOL(cuEventRecord, Event, Stream);
        FBT_SYMBOL(cuEventSynchronize, Event);
        FBT_SYMBOL(cuEventElapsedTime, float *, Event, Event);
        FBT_SYMBOL(cuEventDestroy_v2, Event);
        FBT_SYMBOL(cuMemGetInfo_v2, std::size_t *, std::size_t *);
        FBT_SYMBOL(cuMemAlloc_v2, Address *, std::size_t);
        FBT_SYMBOL(cuMemFree_v2, Address);
        FBT_SYMBOL(cuMemHostAlloc, void **, std::size_t, unsigned);
        FBT_SYMBOL(cuMemFreeHost, void *);
        FBT_SYMBOL(cuMemcpyHtoDAsync_v2, Address, const void *, std::size_t, Stream);
        FBT_SYMBOL(cuMemcpyDtoHAsync_v2, void *, Address, std::size_t, Stream);
#undef FBT_SYMBOL

        Device device                    = 0;
        Context context                  = nullptr;
        std::atomic<std::uint64_t> bytes = 0;

        ~Api()
        {
            if (context)
            {
                static_cast<void>(cuDevicePrimaryCtxRelease_v2(device));
            }
        }
    };

    inline void check(Status status)
    {
        if (status == out_of_memory)
        {
            throw std::bad_alloc();
        }

        if (status != success)
        {
            throw std::runtime_error("CUDA error " + std::to_string(status));
        }
    }

    inline void select(Api &api)
    {
        check(api.cuInit(0));
        int count = 0;
        check(api.cuDeviceGetCount(&count));
        for (int i = 0; i < count; ++i)
        {
            Device device  = 0;
            int capability = 0;
            if (api.cuDeviceGet(&device, i) == success && api.cuDeviceGetAttribute(&capability, compute_capability_major, device) == success &&
                capability >= oldest_capability)
            {
                api.device = device;
                return;
            }
        }

        throw std::runtime_error("no supported device");
    }

    inline void connect(Api &api)
    {
        select(api);
        static_cast<void>(api.cuDevicePrimaryCtxSetFlags_v2(api.device, context_blocks));
        check(api.cuDevicePrimaryCtxRetain(&api.context, api.device));
        check(api.cuCtxSetCurrent(api.context));
    }

    inline Allocation allocate(const std::shared_ptr<Api> &api, std::size_t bytes, bool host)
    {
        check(api->cuCtxSetCurrent(api->context));
        if (host)
        {
            void *memory = nullptr;
            check(api->cuMemHostAlloc(&memory, bytes, 0));

            return {{memory,
                [api](void *ptr)
                {
                    static_cast<void>(api->cuCtxSetCurrent(api->context));
                    static_cast<void>(api->cuMemFreeHost(ptr));
                }}};
        }

        Address address = 0;
        check(api->cuMemAlloc_v2(&address, bytes));
        api->bytes.fetch_add(bytes);

        return {{std::bit_cast<void *>(address),
            [api, bytes](void *ptr)
            {
                static_cast<void>(api->cuCtxSetCurrent(api->context));
                static_cast<void>(api->cuMemFree_v2(std::bit_cast<Address>(ptr)));
                api->bytes.fetch_sub(bytes);
            }}};
    }
}
