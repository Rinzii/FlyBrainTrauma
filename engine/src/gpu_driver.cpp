#include "gpu_batch.hpp"

#include <charconv>
#include <cstdlib>
#include <stdexcept>
#include <string_view>

namespace fbt::gpu
{
    static const char *width_setting(std::uint32_t backend)
    {
        switch (backend)
        {
            case FBT_BACKEND_METAL: return "FBT_METAL_THREADS";
            case FBT_BACKEND_CUDA: return "FBT_CUDA_THREADS";
            default: return "FBT_HIP_THREADS";
        }
    }

    static std::uint32_t group_size(std::uint32_t requested, std::uint32_t backend)
    {
        if (supported_width(requested))
        {
            return requested;
        }

        if (const auto *setting = std::getenv(width_setting(backend)))
        {
            const auto *end   = setting + std::char_traits<char>::length(setting);
            const auto parsed = std::from_chars(setting, end, requested);
            if (parsed.ec == std::errc{} && parsed.ptr == end && supported_width(requested))
            {
                return requested;
            }
        }

        return 512;
    }

    [[maybe_unused]] static std::uint32_t probe(bool (*available)(), std::uint32_t backend) noexcept
    {
        try
        {
            return static_cast<std::uint32_t>(available()) << backend;
        }
        catch (...)
        {
            return 0;
        }
    }

    std::uint32_t supported_backends() noexcept
    {
        std::uint32_t found = 1u << FBT_BACKEND_SCALAR;
#if defined(FBT_ENABLE_METAL)
        found |= probe(metal_available, FBT_BACKEND_METAL);
#endif
#if defined(FBT_ENABLE_HIP)
        found |= probe(hip_available, FBT_BACKEND_HIP);
#endif
#if defined(FBT_ENABLE_CUDA)
        found |= probe(cuda_available, FBT_BACKEND_CUDA);
#endif

        return found;
    }

    static std::uint32_t choose(std::uint32_t requested)
    {
        if (requested != FBT_BACKEND_AUTO)
        {
            return requested;
        }

#if defined(FBT_ENABLE_METAL)
        return FBT_BACKEND_METAL;
#elif defined(FBT_ENABLE_HIP) && defined(FBT_ENABLE_CUDA)
        const auto found = supported_backends();
        const bool only  = (found & (1u << FBT_BACKEND_CUDA)) && !(found & (1u << FBT_BACKEND_HIP));

        return only ? FBT_BACKEND_CUDA : FBT_BACKEND_HIP;
#elif defined(FBT_ENABLE_CUDA)
        return FBT_BACKEND_CUDA;
#else
        return FBT_BACKEND_HIP;
#endif
    }

    std::unique_ptr<Batch> open(
        const Graph &graph, const BrainWiring &wiring, fbt_device &device, std::uint32_t width, std::atomic<const char *> &stage, bool required)
    {
        stage              = "opening accelerator";
        auto candidate     = device;
        candidate.fallback = FBT_DEVICE_NO_RUNTIME;
        candidate.backend  = choose(device.requested);
        candidate.threads  = group_size(width, candidate.backend);
        try
        {
            std::unique_ptr<Transport> driver;
#if defined(FBT_ENABLE_METAL)
            if (candidate.backend == FBT_BACKEND_METAL)
            {
                driver = open_metal(candidate);
            }
#endif
#if defined(FBT_ENABLE_HIP)
            if (candidate.backend == FBT_BACKEND_HIP)
            {
                driver = open_hip(candidate, stage);
            }
#endif
#if defined(FBT_ENABLE_CUDA)
            if (candidate.backend == FBT_BACKEND_CUDA)
            {
                driver = open_cuda(candidate, stage);
            }
#endif
            if (!driver)
            {
                device.fallback = FBT_DEVICE_NOT_BUILT;
                return {};
            }

            stage                     = "uploading connectome";
            auto batch                = std::make_unique<Batch>(std::move(driver), graph, wiring);
            candidate.fallback        = FBT_DEVICE_READY;
            candidate.allocated_bytes = batch->bytes();
            device                    = candidate;
            return batch;
        }
        catch (const std::bad_alloc &)
        {
            if (required)
                throw;
            device.fallback = FBT_DEVICE_MEMORY;
        }
        catch (const std::invalid_argument &)
        {
            if (required)
                throw;
            device.fallback = FBT_DEVICE_GRAPH;
        }
        catch (...)
        {
            if (required)
                throw;
            device.fallback = candidate.fallback;
        }

        return {};
    }
}
