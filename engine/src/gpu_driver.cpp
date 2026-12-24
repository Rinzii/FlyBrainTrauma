#include "gpu_batch.hpp"

#include <charconv>
#include <cstdlib>
#include <stdexcept>
#include <string_view>

namespace fbt::gpu
{
    static std::uint32_t group_size(std::uint32_t requested)
    {
        if (supported_width(requested))
        {
            return requested;
        }

#if defined(FBT_ENABLE_METAL)
        const auto *setting = std::getenv("FBT_METAL_THREADS");
#else
        const auto *setting = std::getenv("FBT_HIP_THREADS");
#endif
        if (setting)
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

    std::unique_ptr<Batch> open(
        const Graph &graph, const BrainWiring &wiring, fbt_device &device, std::uint32_t width, std::atomic<const char *> &stage, bool required)
    {
        stage              = "opening accelerator";
        auto candidate     = device;
        candidate.fallback = FBT_DEVICE_NO_RUNTIME;
        candidate.threads  = group_size(width);
        try
        {
            std::unique_ptr<Transport> driver;
#if defined(FBT_ENABLE_METAL)
            if (device.requested == FBT_BACKEND_METAL || device.requested == FBT_BACKEND_AUTO)
            {
                driver            = open_metal(candidate);
                candidate.backend = FBT_BACKEND_METAL;
            }
#elif defined(FBT_ENABLE_HIP)
            if (device.requested == FBT_BACKEND_HIP || device.requested == FBT_BACKEND_AUTO)
            {
                driver            = open_hip(candidate, stage);
                candidate.backend = FBT_BACKEND_HIP;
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
