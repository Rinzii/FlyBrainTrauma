#include "fbt.h"
#include "graph.hpp"
#include "model.hpp"
#include "workload.hpp"

#include <algorithm>
#include <bit>
#include <charconv>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <print>
#include <span>
#include <string_view>
#include <thread>
#include <vector>

#if defined(_WIN32)
    #include <windows.h>

    #include <psapi.h>
#else
    #include <sys/resource.h>
#endif

namespace
{
    using Clock                 = std::chrono::steady_clock;
    using Milliseconds          = std::chrono::duration<double, std::milli>;
    using fbt::workload::fps;
    using fbt::workload::steps;
    using fbt::workload::stimulus;

    bool number(std::string_view text, std::uint32_t &value)
    {
        const auto end    = text.data() + text.size();
        const auto parsed = std::from_chars(text.data(), end, value);

        return parsed.ec == std::errc{} && parsed.ptr == end;
    }

    void check(fbt_status status, std::string_view operation)
    {
        if (status != FBT_OK)
        {
            std::println(stderr, "{} failed with status {}", operation, status);
            std::exit(1);
        }
    }

    double peak_mib()
    {
#if defined(_WIN32)
        PROCESS_MEMORY_COUNTERS memory{};
        if (GetProcessMemoryInfo(GetCurrentProcess(), &memory, sizeof(memory)))
        {
            return static_cast<double>(memory.PeakWorkingSetSize) / 1048576.0;
        }
#else
        rusage usage{};
        if (getrusage(RUSAGE_SELF, &usage) == 0)
        {
    #if defined(__APPLE__)
            return static_cast<double>(usage.ru_maxrss) / 1048576.0;
    #else
            return static_cast<double>(usage.ru_maxrss) / 1024.0;
    #endif
        }
#endif

        return -1.0;
    }

    std::uint64_t digest(const fbt_command &command, std::uint64_t hash)
    {
        const auto bits = [](float value) { return std::bit_cast<std::uint32_t>(value); };
        const std::uint32_t outputs[]{bits(command.thrust),
            bits(command.turn),
            bits(command.approach),
            bits(command.act_hz),
            bits(command.lc4_hz[0]),
            bits(command.lc4_hz[1]),
            bits(command.lplc2_hz[0]),
            bits(command.lplc2_hz[1]),
            command.giant_fiber_spikes,
            command.turn_spikes[0],
            command.turn_spikes[1],
            command.slice_spikes};

        return fbt::fnv1a(std::as_bytes(std::span(outputs)), hash);
    }

    std::uint64_t advance(fbt_engine *engine, std::string_view mode, std::uint64_t frame, std::uint32_t brains, std::uint64_t &hash)
    {
        const auto owed = static_cast<std::uint32_t>(steps(frame + 1) - steps(frame));
        const fbt_frame_header header{frame + 1, 1, owed};
        fbt_observation *observations = nullptr;
        std::uint32_t capacity        = 0;
        check(fbt_frame_begin(engine, &header, &observations, &capacity), "frame_begin");
        if (capacity < brains)
        {
            check(FBT_CAPACITY, "observation capacity");
        }

        for (std::uint32_t i = 0; i < brains; ++i)
        {
            observations[i] = stimulus(mode, frame, i);
        }

        check(fbt_frame_submit(engine, brains), "frame_submit");
        const fbt_command *commands = nullptr;
        fbt_poll_status status{};
        std::uint32_t count = 0;
        for (;;)
        {
            check(fbt_commands_poll(engine, &commands, &count, &status), "commands_poll");
            if (status.queued_frames == 0)
            {
                break;
            }

            check(fbt_commands_release(engine), "commands_release");
            std::this_thread::yield();
        }

        if (count != brains || status.newest_update_index != header.update_index || status.lag_steps != 0 || status.frames_refused != 0)
        {
            std::println(stderr, "frame {} received {} of {} commands with {} steps outstanding", frame, count, brains, status.lag_steps);
            std::exit(1);
        }

        std::uint64_t spikes = 0;
        for (std::uint64_t i = 0; i < count; ++i)
        {
            const auto &command = commands[i];
            if (command.brain_id != i + 1 || command.body_handle != i + 1001 || command.binding_version != 1 || command.update_index != header.update_index ||
                command.round_epoch != 1 || command.sequence != frame + 1 || command.neural_step != steps(frame + 1) || command.slice_steps != owed ||
                command.flags != 0 || command.slot != 0 || command.kind != FBT_COMMAND_SWIM)
            {
                std::println(stderr, "unexpected command {} at frame {}", i, frame);
                std::exit(1);
            }

            hash = digest(command, hash);
            spikes += command.slice_spikes;
        }

        check(fbt_commands_release(engine), "commands_release");

        return spikes;
    }
}

int main(int argc, char **argv)
{
    const std::string_view mode = argc == 6 ? argv[2] : "";
    std::uint32_t brains = 0, measured = 0, warmup = 0;
    if ((mode != "mixed" && mode != "stress" && mode != "idle" && mode != "seek") || !number(argv[3], brains) || !number(argv[4], measured) ||
        !number(argv[5], warmup) || !brains || !measured)
    {
        std::println(stderr, "usage: fbt_scale graph.fbg mixed|stress|idle|seek COUNT MEASURED_FRAMES WARMUP_FRAMES");
        return 2;
    }

    const fbt_engine_config config{FBT_ABI_VERSION, FBT_BACKEND_SCALAR, 1, brains, brains};
    fbt_engine *engine = nullptr;
    check(fbt_engine_create(&config, &engine), "engine_create");
    check(fbt_graph_load(engine, argv[1]), "graph_load");

    for (std::uint64_t i = 0; i < brains; ++i)
    {
        const fbt_brain_config brain{i + 1, i + 1001, fbt::model::reference_seed + i, 1, 0};
        check(fbt_brain_create(engine, &brain), "brain_create");
    }

    std::uint64_t hash = fbt::fnv_offset_basis;
    for (std::uint64_t frame = 0; frame < warmup; ++frame)
    {
        advance(engine, mode, frame, brains, hash);
    }

    const std::uint64_t frames = static_cast<std::uint64_t>(warmup) + measured;
    std::uint64_t spikes       = 0;
    std::vector<double> latencies(measured);
    const auto start = Clock::now();
    auto previous    = start;
    for (std::uint64_t frame = warmup; frame < frames; ++frame)
    {
        spikes += advance(engine, mode, frame, brains, hash);
        const auto finished       = Clock::now();
        latencies[frame - warmup] = Milliseconds(finished - previous).count();
        previous                  = finished;
    }

    fbt_stats stats{};
    check(fbt_stats_read(engine, &stats), "stats_read");
    check(fbt_engine_shutdown(engine, 5000), "engine_shutdown");
    if (stats.frames_submitted != frames || stats.frames_refused || stats.commands_dropped || stats.records_rejected ||
        stats.slices_completed != frames * brains || stats.commands_published != frames * brains || stats.steps_completed != steps(frames) ||
        stats.steps_owed != steps(frames))
    {
        std::println(stderr, "incomplete simulation or lost commands");
        return 1;
    }

    std::sort(latencies.begin(), latencies.end());
    const auto misses      = latencies.end() - std::upper_bound(latencies.begin(), latencies.end(), 1000.0 / fps);
    const double p95       = latencies[(latencies.size() * 95 - 1) / 100];
    const double wall      = Milliseconds(previous - start).count();
    const double simulated = static_cast<double>(steps(frames) - steps(warmup)) * fbt::model::dt_ms;
    const char *workers    = std::getenv("FBT_WORKERS");
    std::println("mode,brains,workers_env,measured,warmup,wall_ms,sim_ms,realtime_factor,p95_ms,max_ms,misses,peak_mib,spikes,checksum,build,graph,motor_map");
    std::println("{},{},{},{},{},{:.6f},{:.1f},{:.6f},{:.6f},{:.6f},{},{:.2f},{},{:016x},{:016x},{:016x},{:016x}",
        mode,
        brains,
        workers ? workers : "auto",
        measured,
        warmup,
        wall,
        simulated,
        simulated / wall,
        p95,
        latencies.back(),
        misses,
        peak_mib(),
        spikes,
        hash,
        fbt_build_id(),
        stats.graph_checksum,
        stats.motor_map_hash);

    return 0;
}
