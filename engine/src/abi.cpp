#include "activity.hpp"
#include "checkpoint.hpp"
#include "fbt.h"
#include "runtime.hpp"
#if defined(FBT_NATIVE_HELPER)
    #include "helper_engine.hpp"
#endif

#include <ccmath/math/expo/exp.hpp>
#include <ccmath/math/expo/log.hpp>
#include <ccmath/math/power/sqrt.hpp>
#include <ccmath/math/trig/atan.hpp>
#include <ccmath/math/trig/cos.hpp>

#include <cstdint>
#include <memory>
#include <mutex>
#include <unordered_map>

struct fbt_activity
{
    std::shared_ptr<fbt::activity::Capture> trace;
#if defined(FBT_NATIVE_HELPER)
    fbt::helper::Remote remote;
#endif
};

struct fbt_snapshot
{
    std::shared_ptr<fbt::Snapshot> request = std::make_shared<fbt::Snapshot>();
#if defined(FBT_NATIVE_HELPER)
    fbt::helper::Remote remote;
#endif
};

namespace
{
#if defined(FBT_NATIVE_HELPER)
    using Running = fbt::helper::HelperEngine;
#else
    using Running = fbt::Engine;
#endif

    bool supported_backend(std::uint32_t backend) { return backend >= FBT_BACKEND_SCALAR && backend <= FBT_BACKEND_CUDA; }

    struct Registry
    {
        std::mutex mutex;
        std::unordered_map<std::uintptr_t, std::unique_ptr<Running>> engines;
        std::uintptr_t next_id = 1;
    };

    // Leaked so no static destructor joins a worker at exit.
    Registry &registry()
    {
        static Registry *const instance = new Registry;

        return *instance;
    }

    Running *find(fbt_engine *handle)
    {
        Registry &engines = registry();
        std::lock_guard lock(engines.mutex);
        const auto found = engines.engines.find(reinterpret_cast<std::uintptr_t>(handle));

        return found == engines.engines.end() ? nullptr : found->second.get();
    }

    template<typename Call>
    fbt_status guarded(Call call) noexcept
    {
        try
        {
            return call();
        }
        catch (...)
        {
            return FBT_INTERNAL;
        }
    }

    template<typename Call>
    fbt_status with_engine(fbt_engine *handle, Call call) noexcept
    {
        return guarded(
            [&]() -> fbt_status
            {
                Running *engine = find(handle);
                if (engine == nullptr)
                {
                    return FBT_BAD_HANDLE;
                }

                return call(*engine);
            });
    }

    template<typename Record>
    void describe(std::uint32_t *size, std::uint32_t *alignment)
    {
        *size      = sizeof(Record);
        *alignment = alignof(Record);
    }
}

extern "C" {
FBT_API uint32_t fbt_abi_version(void) noexcept { return FBT_ABI_VERSION; }

FBT_API uint32_t fbt_memory_version(void) noexcept { return FBT_MEMORY_VERSION; }

FBT_API fbt_status fbt_activity_start(fbt_engine *engine, uint64_t brain_id, uint32_t channels, int64_t *body_ids, fbt_activity **activity) noexcept
{
    if (!body_ids || !activity || channels < 2 || channels > 512 || channels % 2 != 0)
    {
        return FBT_BAD_ARGUMENT;
    }

    *activity = nullptr;
    return with_engine(engine,
        [&](Running &running)
        {
            auto capture   = std::make_unique<fbt_activity>();
            capture->trace = std::make_shared<fbt::activity::Capture>(channels);
#if defined(FBT_NATIVE_HELPER)
            auto status = running.observe(brain_id, capture->trace, {body_ids, channels});
            capture->remote.attach(running.link(), capture->trace->ticket);
#else
            auto status = running.observe(brain_id, capture->trace, body_ids);
#endif
            if (status == FBT_OK)
            {
                *activity = capture.release();
            }

            return status;
        });
}

FBT_API fbt_status fbt_activity_read(fbt_activity *activity, uint32_t *counts, uint32_t channels, uint64_t *step, uint32_t *steps, uint32_t *missed) noexcept
{
    if (!activity || !counts || !step || !steps || !missed)
    {
        return FBT_BAD_ARGUMENT;
    }

#if defined(FBT_NATIVE_HELPER)
    if (activity->remote.attached())
    {
        return guarded([&] { return activity->remote.read({counts, channels}, *step, *steps, *missed); });
    }
#endif

    return activity->trace->read({counts, channels}, *step, *steps, *missed);
}

FBT_API void fbt_activity_free(fbt_activity *activity) noexcept { delete activity; }

FBT_API fbt_status fbt_correlate(uint32_t backend, const float *readings, uint32_t channels, uint32_t samples, float *matrix, uint32_t *used) noexcept
{
    if (!readings || !matrix || !used)
    {
        return FBT_BAD_ARGUMENT;
    }

    return guarded(
        [&]
        {
#if defined(FBT_NATIVE_HELPER)
            if (const auto status = fbt::helper::correlate(backend, readings, channels, samples, matrix, *used))
            {
                return *status;
            }
#endif

            return fbt::activity::correlate(backend, readings, channels, samples, matrix, *used);
        });
}

FBT_API uint64_t fbt_build_id(void) noexcept { return FBT_BUILD_ID; }

FBT_API uint32_t fbt_supported_backends(void) noexcept { return fbt::gpu::supported_backends(); }

FBT_API float fbt_exp(float value) noexcept { return ccm::exp(value); }

FBT_API float fbt_log(float value) noexcept { return ccm::log(value); }

FBT_API float fbt_cos(float value) noexcept { return ccm::cos(value); }

FBT_API float fbt_atan(float value) noexcept { return ccm::atan(value); }

FBT_API float fbt_sqrt(float value) noexcept { return ccm::sqrt(value); }

FBT_API fbt_status fbt_layout(uint32_t type_id, uint32_t *size, uint32_t *alignment) noexcept
{
    if (size == nullptr || alignment == nullptr)
    {
        return FBT_BAD_ARGUMENT;
    }

    switch (type_id)
    {
        case FBT_TYPE_OBSERVATION: describe<fbt_observation>(size, alignment); break;
        case FBT_TYPE_COMMAND: describe<fbt_command>(size, alignment); break;
        case FBT_TYPE_FRAME_HEADER: describe<fbt_frame_header>(size, alignment); break;
        case FBT_TYPE_ENGINE_CONFIG: describe<fbt_engine_config>(size, alignment); break;
        case FBT_TYPE_BRAIN_CONFIG: describe<fbt_brain_config>(size, alignment); break;
        case FBT_TYPE_STATS: describe<fbt_stats>(size, alignment); break;
        case FBT_TYPE_POLL_STATUS: describe<fbt_poll_status>(size, alignment); break;
        default: return FBT_BAD_ARGUMENT;
    }

    return FBT_OK;
}

FBT_API fbt_status fbt_engine_create(const fbt_engine_config *config, fbt_engine **engine) noexcept
{
    if (config == nullptr || engine == nullptr)
    {
        return FBT_BAD_ARGUMENT;
    }

    if (config->abi_version != FBT_ABI_VERSION)
    {
        return FBT_VERSION_MISMATCH;
    }

    if (config->frame_capacity == 0 || config->records_per_frame == 0 || config->command_capacity == 0)
    {
        return FBT_BAD_ARGUMENT;
    }

    if (!supported_backend(config->backend))
    {
        return FBT_UNSUPPORTED;
    }

    return guarded(
        [&]() -> fbt_status
        {
            auto created      = std::make_unique<Running>(*config);
            Registry &engines = registry();
            std::lock_guard lock(engines.mutex);

            const std::uintptr_t id = engines.next_id++;
            engines.engines.emplace(id, std::move(created));
            *engine = reinterpret_cast<fbt_engine *>(id);

            return FBT_OK;
        });
}

FBT_API fbt_status fbt_engine_configure(fbt_engine *engine, uint32_t backend, uint32_t workers, uint32_t threads) noexcept
{
    return fbt_engine_configure_host(engine, backend, workers, threads, 0);
}

FBT_API fbt_status fbt_engine_configure_host(fbt_engine *engine, uint32_t backend, uint32_t workers, uint32_t threads, uint32_t reserve) noexcept
{
    if (!supported_backend(backend))
    {
        return FBT_UNSUPPORTED;
    }

    if (workers > 512 || reserve > fbt::HostBudget::max_reserve || (threads != 0 && !fbt::gpu::supported_width(threads)))
    {
        return FBT_BAD_ARGUMENT;
    }

    return with_engine(engine, [&](Running &running) { return running.configure(backend, workers, threads, reserve); });
}

FBT_API fbt_status fbt_engine_schedule(
    fbt_engine *engine, uint32_t backend, uint32_t workers, uint32_t threads, uint32_t reserve, uint32_t gpu_limit, uint64_t *ticket) noexcept
{
    if (!supported_backend(backend))
    {
        return FBT_UNSUPPORTED;
    }

    if (!ticket || workers > 512 || gpu_limit > 512 || reserve > fbt::HostBudget::max_reserve || (threads && !fbt::gpu::supported_width(threads)) ||
        ((backend == FBT_BACKEND_SCALAR) != (gpu_limit == 0)))
    {
        return FBT_BAD_ARGUMENT;
    }

    return with_engine(engine, [&](Running &running) { return running.configure(backend, workers, threads, reserve, gpu_limit, ticket); });
}

FBT_API fbt_status fbt_schedule_read(fbt_engine *engine, fbt_schedule *schedule) noexcept
{
    if (!schedule)
    {
        return FBT_BAD_ARGUMENT;
    }

    return with_engine(engine,
        [&](Running &running)
        {
            *schedule = running.schedule();
            return FBT_OK;
        });
}

FBT_API fbt_status fbt_engine_shutdown(fbt_engine *engine, uint32_t timeout_ms) noexcept
{
    return guarded(
        [&]() -> fbt_status
        {
            Running *running = find(engine);
            if (running == nullptr)
            {
                return FBT_BAD_HANDLE;
            }

            if (!running->stop(timeout_ms))
            {
                return FBT_WRONG_STATE;
            }

            std::unique_ptr<Running> stopped;
            {
                Registry &engines = registry();
                std::lock_guard lock(engines.mutex);
                const auto found = engines.engines.find(reinterpret_cast<std::uintptr_t>(engine));
                stopped          = std::move(found->second);
                engines.engines.erase(found);
            }

            return FBT_OK;
        });
}

FBT_API fbt_status fbt_graph_load(fbt_engine *engine, const char *utf8_path) noexcept
{
    return with_engine(engine, [&](Running &running) -> fbt_status { return utf8_path == nullptr ? FBT_BAD_ARGUMENT : running.load_graph(utf8_path); });
}

FBT_API fbt_status fbt_brain_create(fbt_engine *engine, const fbt_brain_config *config) noexcept
{
    return with_engine(engine,
        [&](Running &running) -> fbt_status
        {
            if (config == nullptr || config->reserved != 0)
            {
                return FBT_BAD_ARGUMENT;
            }

            return running.create_brain(*config);
        });
}

FBT_API fbt_status fbt_brain_release(fbt_engine *engine, uint64_t brain_id) noexcept
{
    return with_engine(engine, [&](Running &running) { return running.release_brain(brain_id); });
}

FBT_API fbt_status fbt_brain_rouse(fbt_engine *engine, uint64_t brain_id) noexcept
{
    return with_engine(engine, [&](Running &running) { return running.rouse(brain_id); });
}

FBT_API fbt_status fbt_brain_reset(fbt_engine *engine, uint64_t brain_id) noexcept
{
    return with_engine(engine, [&](Running &running) { return running.reset(brain_id); });
}

FBT_API fbt_status fbt_brains_reset_all(fbt_engine *engine) noexcept
{
    return with_engine(engine, [&](Running &running) { return running.reset(std::nullopt); });
}

FBT_API fbt_status fbt_snapshot_start(fbt_engine *engine, uint64_t brain_id, uint32_t loading, fbt_snapshot **snapshot) noexcept
{
    return with_engine(engine,
        [&](Running &running) -> fbt_status
        {
            if (!snapshot || loading > 1)
            {
                return FBT_BAD_ARGUMENT;
            }

            auto handle              = std::make_unique<fbt_snapshot>();
            handle->request->loading = loading == 1;
            const auto status        = running.snapshot(brain_id, handle->request);
#if defined(FBT_NATIVE_HELPER)
            handle->remote.attach(running.link(), handle->request->ticket);
#endif
            *snapshot                = status == FBT_OK ? handle.release() : nullptr;

            return status;
        });
}

FBT_API fbt_status fbt_snapshot_read(fbt_snapshot *snapshot, const uint8_t **bytes, uint32_t *size) noexcept
{
    if (!snapshot || !bytes || !size || snapshot->request->loading)
    {
        return FBT_BAD_ARGUMENT;
    }

    const auto &request = *snapshot->request;
    const auto status   = request.status.load();
    if (status == FBT_OK)
    {
        if (request.bytes.size() > UINT32_MAX)
        {
            return FBT_INTERNAL;
        }

        *bytes = reinterpret_cast<const uint8_t *>(request.bytes.data());
        *size  = static_cast<std::uint32_t>(request.bytes.size());
    }

    return status;
}

FBT_API fbt_status fbt_snapshot_decode(fbt_snapshot *snapshot, const uint8_t *bytes, uint32_t size) noexcept
{
    return guarded(
        [&]() -> fbt_status
        {
            if (!snapshot || !bytes || !snapshot->request->loading || snapshot->request->status.load() != FBT_CAPACITY)
            {
                return FBT_BAD_ARGUMENT;
            }

            auto &request = *snapshot->request;
#if defined(FBT_NATIVE_HELPER)
            if (snapshot->remote.attached())
            {
                return snapshot->remote.decode(request, std::as_bytes(std::span(bytes, size)));
            }
#endif

            request.replacement = fbt::Checkpoint::restore(*request.graph, *request.wiring, request.seed, std::as_bytes(std::span(bytes, size)));
            if (!request.replacement)
            {
                return FBT_BAD_ARGUMENT;
            }

            request.status.store(FBT_OK);

            return FBT_OK;
        });
}

FBT_API fbt_status fbt_snapshot_install(fbt_engine *engine, fbt_snapshot *snapshot) noexcept
{
    return with_engine(engine, [&](Running &running) -> fbt_status { return snapshot ? running.install(snapshot->request) : FBT_BAD_ARGUMENT; });
}

FBT_API void fbt_snapshot_free(fbt_snapshot *snapshot) noexcept { delete snapshot; }

FBT_API fbt_status fbt_channel_mute(fbt_engine *engine, uint64_t brain_id, uint32_t muted) noexcept
{
    return with_engine(engine, [&](Running &running) -> fbt_status { return muted > 1 ? FBT_BAD_ARGUMENT : running.mute(brain_id, muted == 1); });
}

FBT_API fbt_status fbt_frame_begin(fbt_engine *engine, const fbt_frame_header *header, fbt_observation **records, uint32_t *capacity) noexcept
{
    return with_engine(engine,
        [&](Running &running) -> fbt_status
        {
            if (header == nullptr || records == nullptr || capacity == nullptr)
            {
                return FBT_BAD_ARGUMENT;
            }

            return running.frame_begin(*header, records, capacity);
        });
}

FBT_API fbt_status fbt_frame_wait(fbt_engine *engine, const fbt_frame_header *header, fbt_observation **records, uint32_t *capacity) noexcept
{
    return with_engine(engine,
        [&](Running &running) -> fbt_status
        { return header && records && capacity ? running.frame_begin(*header, records, capacity, true) : FBT_BAD_ARGUMENT; });
}

FBT_API fbt_status fbt_frame_experiences(fbt_engine *engine, fbt_experience **experiences) noexcept
{
    return with_engine(engine, [&](Running &running) -> fbt_status { return experiences ? running.experiences(experiences) : FBT_BAD_ARGUMENT; });
}

FBT_API fbt_status fbt_memory_read(fbt_engine *engine, uint64_t brain_id, fbt_memory *reading) noexcept
{
    return with_engine(engine, [&](Running &running) -> fbt_status { return reading ? running.memory(brain_id, reading) : FBT_BAD_ARGUMENT; });
}

FBT_API fbt_status fbt_frame_submit(fbt_engine *engine, uint32_t count) noexcept
{
    return with_engine(engine, [&](Running &running) { return running.frame_submit(count); });
}

FBT_API fbt_status fbt_commands_poll(fbt_engine *engine, const fbt_command **records, uint32_t *count, fbt_poll_status *status) noexcept
{
    return with_engine(engine,
        [&](Running &running) -> fbt_status
        {
            if (records == nullptr || count == nullptr || status == nullptr)
            {
                return FBT_BAD_ARGUMENT;
            }

            return running.poll(records, count, status);
        });
}

FBT_API fbt_status fbt_commands_release(fbt_engine *engine) noexcept
{
    return with_engine(engine, [&](Running &running) { return running.release_commands(); });
}

FBT_API fbt_status fbt_device_read(fbt_engine *engine, fbt_device *device) noexcept
{
    return with_engine(engine,
        [&](Running &running) -> fbt_status
        {
            if (!device)
            {
                return FBT_BAD_ARGUMENT;
            }

            *device = running.device();

            return FBT_OK;
        });
}

FBT_API fbt_status fbt_stats_read(fbt_engine *engine, fbt_stats *stats) noexcept
{
    return with_engine(engine,
        [&](Running &running) -> fbt_status
        {
            if (stats == nullptr)
            {
                return FBT_BAD_ARGUMENT;
            }

            return running.stats(*stats);
        });
}

FBT_API fbt_status fbt_worker_detail(fbt_engine *engine, char *detail, uint32_t capacity) noexcept
{
    if (!detail || !capacity)
    {
        return FBT_BAD_ARGUMENT;
    }

    return with_engine(engine,
        [&](Running &running)
        {
            running.worker_detail(detail, capacity);
            return FBT_OK;
        });
}
}
