#include "checkpoint.hpp"
#include "fbt.h"
#include "rng.hpp"
#include "workload.hpp"

#include <ccmath/math/basic/fabs.hpp>
#include <ccmath/math/basic/max.hpp>
#include <ccmath/math/basic/min.hpp>
#include <ccmath/math/compare/isfinite.hpp>
#include <ccmath/math/compare/isnan.hpp>

#include <algorithm>
#include <charconv>
#include <chrono>
#include <cstring>
#include <fstream>
#include <iostream>
#include <memory>
#include <numeric>
#include <span>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

#if defined(_WIN32)
    #define NOMINMAX
    #include <windows.h>

    #include <psapi.h>
#else
    #include <sys/resource.h>
#endif

using Clock = std::chrono::steady_clock;
using fbt::workload::steps;

static void require(bool valid, std::string_view message)
{
    if (!valid)
    {
        throw std::runtime_error(std::string(message));
    }
}

static void check(fbt_status status, std::string_view operation)
{
    if (status != FBT_OK)
    {
        throw std::runtime_error(std::string(operation) + " failed with status " + std::to_string(status));
    }
}

static std::string backend_name(std::uint32_t backend)
{
    switch (backend)
    {
        case FBT_BACKEND_HIP: return "HIP";
        case FBT_BACKEND_METAL: return "Metal";
        case FBT_BACKEND_CUDA: return "CUDA";
        default: return "CPU";
    }
}

static double peak_mib()
{
#if defined(_WIN32)
    PROCESS_MEMORY_COUNTERS counters{};
    require(GetProcessMemoryInfo(GetCurrentProcess(), &counters, sizeof(counters)) != 0, "process memory unavailable");

    return static_cast<double>(counters.PeakWorkingSetSize) / 1048576.0;
#else
    rusage usage{};
    require(getrusage(RUSAGE_SELF, &usage) == 0, "process memory unavailable");
    #if defined(__APPLE__)
    return static_cast<double>(usage.ru_maxrss) / 1048576.0;
    #else
    return static_cast<double>(usage.ru_maxrss) / 1024.0;
    #endif
#endif
}

struct Frame
{
    fbt_frame_header header{};
    std::uint32_t count{};
    std::vector<fbt_observation> observations;
    std::vector<fbt_experience> experiences;
};

struct Trial
{
    std::vector<std::uint64_t> seeds;
    std::vector<Frame> frames;
    std::uint64_t ticks{};
    std::size_t slices{};

    void add(Frame frame)
    {
        ticks += frame.header.steps_owed;
        slices += frame.count;
        frames.push_back(std::move(frame));
    }

    void replay(const char *path, std::uint32_t limit)
    {
        std::ifstream input(path, std::ios::binary);
        auto read = [&](auto *dest, std::size_t count)
        {
            if (count)
            {
                input.read(reinterpret_cast<char *>(dest), static_cast<std::streamsize>(count * sizeof(*dest)));
                require(input.good(), "truncated replay");
            }
        };

        char magic[8];
        read(magic, sizeof(magic));
        require(std::string_view(magic, 8) == "FBTPLAY1", "invalid replay");

        while ((!limit || frames.size() < limit) && input.peek() != std::char_traits<char>::eof())
        {
            Frame frame;
            read(&frame.header, 1);
            read(&frame.count, 1);
            std::uint32_t present{};
            read(&present, 1);
            require(frame.header.update_index == frames.size() && frame.header.steps_owed > 0 && frame.header.steps_owed <= FBT_MAX_STEPS_PER_FRAME,
                "invalid replay frame");
            require(frame.count && frame.count <= 512 && frame.count >= seeds.size() && present <= frame.count, "invalid replay crew size");

            std::vector<std::uint64_t> current(frame.count);
            read(current.data(), current.size());
            require(std::equal(seeds.begin(), seeds.end(), current.begin()), "changed replay binding");
            seeds = std::move(current);

            frame.observations.resize(present);
            frame.experiences.resize(present);
            read(frame.observations.data(), present);
            read(frame.experiences.data(), present);
            add(std::move(frame));
        }

        require(!frames.empty() && (!limit || frames.size() == limit), "insufficient replay frames");
    }

    void scale_replay(std::uint32_t crew)
    {
        const auto recorded = seeds.size();
        if (recorded == crew)
        {
            return;
        }

        for (std::size_t i = recorded; i < crew; ++i)
        {
            auto seed = fbt::rng::step_key(seeds[i % recorded], i);
            while (std::ranges::find(seeds, seed) != seeds.end())
            {
                ++seed;
            }

            seeds.push_back(seed);
        }

        seeds.resize(crew);
        slices = 0;
        for (auto &frame: frames)
        {
            frame.count = frame.count == recorded ? crew : ccm::min(frame.count, crew);
            slices += frame.count;

            const auto inputs   = std::move(frame.observations);
            const auto outcomes = std::move(frame.experiences);
            frame.observations.clear();
            frame.experiences.clear();
            for (std::size_t base = 0; base < frame.count; base += recorded)
            {
                for (std::size_t i = 0; i < inputs.size(); ++i)
                {
                    auto observation = inputs[i];
                    require(observation.brain_id > 0 && observation.brain_id <= recorded, "invalid recorded brain");
                    observation.brain_id += base;
                    if (observation.brain_id <= frame.count)
                    {
                        observation.body_handle = observation.brain_id;
                        frame.observations.push_back(observation);
                        frame.experiences.push_back(outcomes[i]);
                    }
                }
            }
        }

        std::cout << "scaled_replay source_brains=" << recorded << " target_brains=" << crew << '\n';
    }

    void generate(std::string_view mode, std::uint32_t count, std::uint32_t length, bool learning)
    {
        require(mode == "idle" || mode == "mixed" || mode == "seek" || mode == "stress", "unknown workload");

        for (std::uint32_t i = 0; i < count; ++i)
        {
            seeds.push_back(fbt::model::reference_seed + i);
        }

        for (std::uint64_t update = 0; update < length; ++update)
        {
            Frame frame;
            frame.header = {update, 1, static_cast<std::uint32_t>(steps(update + 1) - steps(update))};
            frame.count  = count;
            frame.experiences.resize(count);
            frame.observations.reserve(count);
            for (std::uint32_t i = 0; i < count; ++i)
            {
                auto observation        = fbt::workload::stimulus(mode, update, i);
                observation.body_handle = observation.brain_id;
                frame.observations.push_back(observation);

                if (learning)
                {
                    const bool reward    = ((update / 12 + i) % 2) == 0;
                    frame.experiences[i] = {i + 1, i + 17, reward ? 3u : 0u, reward ? 0u : 3u, 0};
                }
            }

            add(std::move(frame));
        }
    }
};

struct Reading
{
    fbt_command command{};
    fbt_memory memory{};

    void compare(const Reading &other) const
    {
        static_assert(sizeof(fbt_command) == 112 && sizeof(fbt_memory) == 72);
        if (std::memcmp(&command, &other.command, sizeof(command)) || std::memcmp(&memory, &other.memory, sizeof(memory)))
        {
            throw std::runtime_error(
                "command or memory mismatch for brain " + std::to_string(command.brain_id) + " at frame " + std::to_string(command.update_index));
        }
    }
};

using Snapshot = std::unique_ptr<fbt_snapshot, decltype(&fbt_snapshot_free)>;

static std::vector<std::uint8_t> save(fbt_engine *engine, std::uint64_t id)
{
    fbt_snapshot *request = nullptr;
    check(fbt_snapshot_start(engine, id, 0, &request), "snapshot start");
    Snapshot snapshot(request, fbt_snapshot_free);
    const std::uint8_t *bytes = nullptr;
    std::uint32_t size        = 0;
    fbt_status status;
    const auto deadline = Clock::now() + std::chrono::minutes(2);
    while ((status = fbt_snapshot_read(request, &bytes, &size)) == FBT_CAPACITY)
    {
        require(Clock::now() < deadline, "snapshot timeout");
        std::this_thread::yield();
    }

    check(status, "snapshot read");

    return {bytes, bytes + size};
}

static void install(fbt_engine *engine, std::uint64_t id, const std::vector<std::uint8_t> &bytes)
{
    fbt_snapshot *request = nullptr;
    check(fbt_snapshot_start(engine, id, 1, &request), "snapshot load");
    Snapshot snapshot(request, fbt_snapshot_free);
    check(fbt_snapshot_decode(request, bytes.data(), static_cast<std::uint32_t>(bytes.size())), "snapshot decode");
    check(fbt_snapshot_install(engine, request), "snapshot install");
}

struct ActivityWindow
{
    static constexpr std::uint32_t channels = 512;
    std::unique_ptr<fbt_activity, decltype(&fbt_activity_free)> handle{nullptr, fbt_activity_free};
    std::vector<std::int64_t> ids;
    std::vector<std::uint32_t> counts;
    std::vector<float> rows;
    std::size_t current   = 0;
    std::uint32_t samples = 0;

    void start(fbt_engine *engine, std::size_t frames)
    {
        require(frames >= 2, "correlation requires two or more frames");
        samples = static_cast<std::uint32_t>(ccm::min<std::size_t>(frames, 256));
        counts.resize(channels);
        rows.resize(channels * samples);
        ids.resize(channels);

        fbt_activity *capture = nullptr;
        check(fbt_activity_start(engine, 1, channels, ids.data(), &capture), "watch Kenyon cells");
        handle.reset(capture);
    }

    void read(std::uint64_t expected)
    {
        if (!handle || current == samples)
        {
            return;
        }

        std::uint64_t step  = 0;
        std::uint32_t steps = 0, missed = 0;
        check(fbt_activity_read(handle.get(), counts.data(), channels, &step, &steps, &missed), "read Kenyon spikes");
        require(step == expected && steps && !missed, "lost or misaligned Kenyon samples");

        for (std::uint32_t i = 0; i < channels; ++i)
        {
            rows[i * samples + current] = static_cast<float>(counts[i]);
        }

        ++current;
        if (current == samples)
        {
            handle.reset();
        }
    }

    void compare(const ActivityWindow &reference, std::uint32_t backend) const
    {
        require(current == samples && rows == reference.rows && ids == reference.ids, "Kenyon spike trains differ");
        std::vector<float> expected(channels * channels);
        std::uint32_t used = 0;
        check(fbt_correlate(FBT_BACKEND_SCALAR, rows.data(), channels, samples, expected.data(), &used), "CPU correlation");

        std::vector<float> observed(expected.size());
        check(fbt_correlate(backend, rows.data(), channels, samples, observed.data(), &used), "device correlation");
        require(used == backend, "matrix calculation fell back to CPU");

        float error       = 0;
        std::size_t pairs = 0;
        for (std::size_t i = 0; i < observed.size(); ++i)
        {
            if (ccm::isnan(expected[i]))
            {
                require(ccm::isnan(observed[i]), "constant channel must be undefined");
                continue;
            }

            require(ccm::isfinite(observed[i]), "invalid correlation");
            error = ccm::max(error, ccm::abs(expected[i] - observed[i]));
            ++pairs;
        }

        require(error < 0.00002f, "correlation exceeds tolerance");
        std::cout << "matrix backend=" << used << " channels=" << channels << " samples=" << samples << " defined=" << pairs << " max_error=" << error
                  << " spike_counts=exact\n";
    }
};

static double worker_cpu_ms()
{
#if defined(_WIN32)
    const auto spent = [](auto query, HANDLE handle)
    {
        FILETIME created{}, exited{}, kernel{}, user{};
        query(handle, &created, &exited, &kernel, &user);
        const auto ticks = [](FILETIME time) { return ULARGE_INTEGER{{time.dwLowDateTime, time.dwHighDateTime}}.QuadPart; };

        return static_cast<double>(ticks(kernel) + ticks(user)) / 10'000.0;
    };

    return spent(GetProcessTimes, GetCurrentProcess()) - spent(GetThreadTimes, GetCurrentThread());
#else
    const auto spent = [](clockid_t clock)
    {
        timespec time{};
        clock_gettime(clock, &time);

        return static_cast<double>(time.tv_sec) * 1'000.0 + static_cast<double>(time.tv_nsec) / 1'000'000.0;
    };

    return spent(CLOCK_PROCESS_CPUTIME_ID) - spent(CLOCK_THREAD_CPUTIME_ID);
#endif
}

struct FrameTimes
{
    std::vector<double> latency;
    double kernel_ms   = 0;
    double sync_ms     = 0;
    double transfer_ms = 0;
    double worker_ms   = 0;
    std::size_t late   = 0;

    void record(Clock::time_point start, const fbt_device &device)
    {
        const auto ms = std::chrono::duration<double, std::milli>(Clock::now() - start).count();
        latency.push_back(ms);
        late += ms * fbt::workload::fps > 1000.0;
        kernel_ms += device.kernel_ms;
        sync_ms += device.sync_ms;
        transfer_ms += device.upload_ms + device.download_ms;
        worker_ms += device.worker_ms;
    }

    void report()
    {
        std::ranges::sort(latency);
        const auto count = static_cast<double>(latency.size());
        std::cout << " mean_latency_ms=" << std::accumulate(latency.begin(), latency.end(), 0.0) / count
                  << " p95_ms=" << latency[(latency.size() * 95 - 1) / 100] << " p99_ms=" << latency[(latency.size() * 99 - 1) / 100]
                  << " max_ms=" << latency.back() << " over_60hz=" << late << " mean_gpu_ms=" << kernel_ms / count << " mean_sync_ms=" << sync_ms / count
                  << " mean_copy_ms=" << transfer_ms / count << " mean_worker_ms=" << worker_ms / count;
    }
};

struct Run
{
    ActivityWindow activity;
    fbt_engine *engine = nullptr;
    std::uint32_t backend;
    std::vector<std::uint64_t> ticks;
    std::vector<std::uint64_t> sequence;
    std::uint64_t spikes   = 0;
    std::uint64_t pairings = 0;

    explicit Run(std::uint32_t requested) : backend(requested) {}
    Run(const Run &)            = delete;
    Run &operator=(const Run &) = delete;

    ~Run()
    {
        if (engine)
        {
            fbt_engine_shutdown(engine, 60000);
        }
    }

    fbt_device device() const
    {
        fbt_device info{};
        check(fbt_device_read(engine, &info), "device read");
        require(info.requested == backend, "backend request changed");
        if (backend == FBT_BACKEND_AUTO)
        {
            require((info.backend != FBT_BACKEND_SCALAR && info.backend != FBT_BACKEND_AUTO && info.fallback == FBT_DEVICE_READY) ||
                        (info.backend == FBT_BACKEND_SCALAR &&
                            ((info.fallback >= FBT_DEVICE_NOT_BUILT && info.fallback <= FBT_DEVICE_MEMORY) || info.fallback == FBT_DEVICE_HEADROOM)),
                "automatic backend selection failed");
        }
        else if (info.backend != backend || info.fallback != FBT_DEVICE_READY)
        {
            throw std::runtime_error(backend_name(backend) + " required, got " + info.name + " fallback=" + std::to_string(info.fallback));
        }

        return info;
    }

    void bind(std::span<const std::uint64_t> seeds)
    {
        while (ticks.size() < seeds.size())
        {
            const auto i = ticks.size();
            const fbt_brain_config binding{i + 1, i + 1, seeds[i], 1, 0};
            check(fbt_brain_create(engine, &binding), "brain create");
            ticks.push_back(0);
            sequence.push_back(0);
        }
    }

    void open(const char *path, const Trial &trial, std::uint32_t reserve = 0)
    {
        const auto capacity = static_cast<std::uint32_t>(trial.seeds.size());
        const fbt_engine_config config{FBT_ABI_VERSION, backend, 1, capacity, capacity};
        check(fbt_engine_create(&config, &engine), "engine create");

        if (reserve)
        {
            check(fbt_engine_configure_host(engine, backend, 0, 0, reserve), "host reserve");
        }

        check(fbt_graph_load(engine, path), "graph load");
        bind(std::span(trial.seeds).first(trial.frames.front().count));
        device();
    }

    void advance(const Frame &frame, std::span<Reading> output)
    {
        fbt_observation *observations = nullptr;
        fbt_experience *experiences   = nullptr;
        std::uint32_t capacity        = 0;
        check(fbt_frame_begin(engine, &frame.header, &observations, &capacity), "frame begin");
        require(capacity >= frame.observations.size(), "insufficient frame capacity");
        check(fbt_frame_experiences(engine, &experiences), "frame experiences");
        std::ranges::copy(frame.observations, observations);
        std::ranges::copy(frame.experiences, experiences);
        check(fbt_frame_submit(engine, static_cast<std::uint32_t>(frame.observations.size())), "frame submit");

        const fbt_command *commands = nullptr;
        fbt_poll_status status{};
        std::uint32_t count = 0;
        const auto deadline = Clock::now() + std::chrono::minutes(2);
        for (;;)
        {
            check(fbt_commands_poll(engine, &commands, &count, &status), "commands poll");
            if (!status.queued_frames)
            {
                break;
            }

            check(fbt_commands_release(engine), "commands release");
            require(Clock::now() < deadline, "frame timeout");
            std::this_thread::yield();
        }

        require(count == output.size() && status.newest_update_index == frame.header.update_index && !status.lag_steps && !status.frames_refused,
            "missing commands or outstanding steps");

        for (std::uint32_t i = 0; i < count; ++i)
        {
            auto &command         = output[i].command;
            command               = commands[i];
            command.slice_wall_ms = 0;
            ticks[i] += frame.header.steps_owed;
            ++sequence[i];
            require(command.brain_id == i + 1 && command.body_handle == i + 1 && command.update_index == frame.header.update_index &&
                        command.round_epoch == frame.header.round_epoch && command.sequence == sequence[i] && command.neural_step == ticks[i] &&
                        command.slice_steps == frame.header.steps_owed,
                "unexpected per-brain clock or identity");
            spikes += command.slice_spikes;
        }

        check(fbt_commands_release(engine), "commands release");

        activity.read(ticks.front());
        pairings = 0;
        for (std::uint32_t i = 0; i < count; ++i)
        {
            check(fbt_memory_read(engine, i + 1, &output[i].memory), "memory read");
            require(output[i].memory.step == ticks[i], "stale memory");
            pairings += output[i].memory.pairings;
        }
    }

    void run(const Trial &trial, std::span<Reading> reference, bool compare, bool paced)
    {
        std::vector<Reading> current(trial.seeds.size());
        FrameTimes times;
        times.latency.reserve(trial.frames.size());
        const auto cpu_before = worker_cpu_ms();
        auto start            = Clock::now();
        auto due              = start;
        for (const auto &frame: trial.frames)
        {
            if (paced)
            {
                due += std::chrono::nanoseconds(std::chrono::seconds(1)) / fbt::workload::fps;
                std::this_thread::sleep_until(due);
            }

            auto before = Clock::now();
            bind(std::span(trial.seeds).first(frame.count));
            auto outputs = std::span(current).first(frame.count);
            advance(frame, outputs);
            times.record(before, device());

            if (compare)
            {
                for (std::size_t i = 0; i < frame.count; ++i)
                {
                    reference[i].compare(outputs[i]);
                }
            }
            else
            {
                std::ranges::copy(outputs, reference.begin());
            }

            reference = reference.subspan(frame.count);
        }

        const double wall   = std::chrono::duration<double>(Clock::now() - start).count();
        const double cpu_ms = worker_cpu_ms() - cpu_before;
        fbt_stats stats{};
        check(fbt_stats_read(engine, &stats), "stats read");
        require(stats.frames_submitted == trial.frames.size() && stats.steps_owed == trial.ticks && stats.steps_completed == trial.ticks &&
                    stats.slices_completed == trial.slices && stats.commands_published == trial.slices && !stats.commands_dropped && !stats.records_rejected &&
                    !stats.frames_refused,
            "lost simulation time or commands");

        const auto info = device();
        require(info.backend == FBT_BACKEND_SCALAR || info.dispatches != 0, "GPU reported no dispatches");

        std::cout << (compare ? "candidate" : "reference") << " backend=" << info.backend << " fallback=" << info.fallback << " device=" << info.name
                  << " threads=" << info.threads << " spikes=" << spikes << " pairings=" << pairings << " seconds=" << wall
                  << " rtf=" << static_cast<double>(trial.ticks) / (fbt::model::steps_per_second * wall)
                  << " mean_ms=" << wall * 1000.0 / static_cast<double>(trial.frames.size())
                  << " mean_cpu_ms=" << cpu_ms / static_cast<double>(trial.frames.size());
        times.report();
        std::cout << " dispatches=" << info.dispatches << " allocated_bytes=" << info.allocated_bytes << " free_bytes=" << info.free_bytes
                  << " total_bytes=" << info.total_bytes << " last_kernel_ms=" << info.kernel_ms << " last_upload_ms=" << info.upload_ms
                  << " last_download_ms=" << info.download_ms << " last_sync_ms=" << info.sync_ms << " last_worker_ms=" << info.worker_ms << '\n';
    }
};

static void lifecycle(const Trial &trial, const fbt::Graph &graph, const fbt::BrainWiring &wiring, Run &cpu, Run &candidate, bool state_only)
{
    auto canonical = [&](fbt_engine *engine, std::size_t i)
    {
        auto bytes = save(engine, i + 1);
        auto brain = fbt::Checkpoint::restore(graph, wiring, trial.seeds[i], std::as_bytes(std::span(bytes)));
        require(brain != nullptr, "invalid state snapshot");

        return fbt::Checkpoint::capture(*brain);
    };

    auto verify = [&]
    {
        for (std::size_t i = 0; i < trial.seeds.size(); ++i)
        {
            if (canonical(cpu.engine, i) != canonical(candidate.engine, i))
            {
                throw std::runtime_error("canonical state mismatch for brain " + std::to_string(i + 1));
            }
        }
    };

    verify();
    if (state_only)
    {
        return;
    }

    const auto initial = candidate.backend;
    auto next          = trial.frames.back();
    std::vector<Reading> expected(next.count), observed(next.count);
    auto change = [&](std::uint32_t backend, std::uint32_t workers, std::uint32_t threads)
    {
        check(fbt_engine_configure(candidate.engine, backend, workers, threads), "compute settings");
        candidate.backend = backend;
        ++next.header.update_index;
        cpu.advance(next, expected);
        candidate.advance(next, observed);
        for (std::size_t i = 0; i < next.count; ++i)
        {
            expected[i].compare(observed[i]);
        }

        const auto device = candidate.device();
        if (device.backend == FBT_BACKEND_SCALAR)
        {
            require(device.threads > 0 && device.threads <= workers, "CPU worker cap ignored");
        }
        else
        {
            require(device.threads == threads && device.dispatches > 0, "GPU group size ignored");
        }

        verify();
    };

    change(FBT_BACKEND_SCALAR, 1, 0);
    change(FBT_BACKEND_SCALAR, 4, 0);
    change(FBT_BACKEND_SCALAR, 2, 0);
    change(initial, 2, 128);
    change(initial, 2, 256);
    change(initial, 1, 1024);
    change(FBT_BACKEND_SCALAR, 1, 0);
    change(initial, 4, 512);
    std::cout << "live settings: 8 transitions, commands and canonical state matched\n";

    if (next.count > 1 && candidate.device().backend != FBT_BACKEND_SCALAR)
    {
        for (auto quota: {1u, next.count - 1u, next.count})
        {
            std::uint64_t ticket = 0;
            check(fbt_engine_schedule(candidate.engine, initial, 2, 512, 25, quota, &ticket), "hybrid placement");
            ++next.header.update_index;
            cpu.advance(next, expected);
            candidate.advance(next, observed);
            fbt_schedule reading{};
            check(fbt_schedule_read(candidate.engine, &reading), "schedule reading");
            require(reading.applied == ticket && reading.gpu_brains == quota && reading.cpu_brains == next.count - quota, "wrong CPU/GPU split");

            for (std::size_t i = 0; i < next.count; ++i)
            {
                expected[i].compare(observed[i]);
            }

            verify();
        }

        std::cout << "hybrid migration: commands, memory and canonical state matched\n";
    }

    auto saved = save(candidate.engine, 1);
    check(fbt_brain_reset(candidate.engine, 1), "single reset");
    require(canonical(candidate.engine, 0) == fbt::Checkpoint::capture(fbt::Brain(graph, trial.seeds[0], wiring)), "single reset mismatch");

    install(candidate.engine, 1, saved);
    candidate.sequence[0] = 0;
    verify();

    ++next.header.update_index;
    cpu.advance(next, expected);
    candidate.advance(next, observed);
    expected[0].command.sequence = 1;
    for (std::size_t i = 0; i < next.count; ++i)
    {
        expected[i].compare(observed[i]);
    }

    verify();

    for (auto *run: {&cpu, &candidate})
    {
        check(fbt_brains_reset_all(run->engine), "bulk reset");
        std::ranges::fill(run->ticks, 0);
        std::ranges::fill(run->sequence, 0);
    }

    for (std::size_t i = 0; i < next.count; ++i)
    {
        require(canonical(candidate.engine, i) == fbt::Checkpoint::capture(fbt::Brain(graph, trial.seeds[i], wiring)), "bulk reset mismatch");
    }

    ++next.header.update_index;
    cpu.advance(next, expected);
    candidate.advance(next, observed);

    for (std::size_t i = 0; i < next.count; ++i)
    {
        expected[i].compare(observed[i]);
    }

    verify();
    candidate.device();
}

static std::uint32_t positive(std::string_view text)
{
    std::uint32_t value{};
    const auto end    = text.data() + text.size();
    const auto parsed = std::from_chars(text.data(), end, value);
    require(parsed.ec == std::errc{} && parsed.ptr == end && value != 0, "expected a positive integer");

    return value;
}

int main(int argc, char **argv)
try
{
    constexpr std::string_view usage = "fbt_validate graph.fbg [--cpu|--hip|--cuda|--metal|--auto] [--frames N] [--reserve PERCENT] [--matrix] "
                                       "[--state-only] [--paced] [--replay FILE [--scale-to N] | "
                                       "--brains N --mode mixed|stress|idle|seek --learning]";
    require(argc >= 2, usage);
    std::uint32_t backend = 0;
    std::uint32_t reserve = 0;
    bool matrix               = false;
    bool state_only           = false;
    bool paced                = false;
    std::uint32_t scaled_crew = 0;
    bool learning        = false;
    std::uint32_t count  = 0;
    std::uint32_t length = 0;
    std::string_view mode;
    const char *replay = nullptr;
    for (int i = 2; i < argc; ++i)
    {
        const std::string_view option = argv[i];
        if (option == "--cpu" || option == "--auto" || option == "--metal" || option == "--hip" || option == "--cuda")
        {
            require(backend == 0, "choose one backend");
            if (option == "--cpu")
            {
                backend = FBT_BACKEND_SCALAR;
            }
            else if (option == "--auto")
            {
                backend = FBT_BACKEND_AUTO;
            }
            else
            {
                backend = option == "--metal" ? FBT_BACKEND_METAL : option == "--cuda" ? FBT_BACKEND_CUDA : FBT_BACKEND_HIP;
            }
        }
        else if (option == "--matrix")
        {
            matrix = true;
        }
        else if (option == "--state-only")
        {
            state_only = true;
        }
        else if (option == "--paced")
        {
            paced = true;
        }
        else if (option == "--learning")
        {
            learning = true;
        }
        else
        {
            require(++i < argc, usage);
            if (option == "--brains")
            {
                count = positive(argv[i]);
                require(count <= 512, "maximum 512 brains");
            }
            else if (option == "--scale-to")
            {
                scaled_crew = positive(argv[i]);
                require(scaled_crew <= 512, "maximum 512 brains");
            }
            else if (option == "--reserve")
            {
                reserve = positive(argv[i]);
                require(reserve <= 75, "maximum reserve 75 percent");
            }
            else if (option == "--frames")
            {
                length = positive(argv[i]);
            }
            else if (option == "--mode")
            {
                mode = argv[i];
            }
            else if (option == "--replay")
            {
                replay = argv[i];
            }
            else
            {
                throw std::runtime_error(std::string(usage));
            }
        }
    }

    Trial trial;
    if (replay)
    {
        require(!count && !learning && mode.empty(), "replay uses the recorded bindings and experiences");
        trial.replay(replay, length);
        if (scaled_crew)
        {
            trial.scale_replay(scaled_crew);
        }
    }
    else
    {
        require(!scaled_crew, "--scale-to requires a replay");
        mode = mode.empty() ? "mixed" : mode;
        trial.generate(mode, count ? count : 2, length ? length : 12, learning);
    }

    Run candidate(backend ? backend : FBT_BACKEND_HIP);
    candidate.open(argv[1], trial, reserve);

    if (reserve)
    {
        std::cout << "host reserve=" << reserve << " initial_backend=" << candidate.device().backend << '\n';
    }

    Run cpu(FBT_BACKEND_SCALAR);
    cpu.open(argv[1], trial);

    std::cout << "build=" << fbt_build_id() << " workload=" << (replay ? replay : mode) << " experiences="
              << (replay        ? "recorded"
                     : learning ? "training"
                                : "none")
              << " brains=" << trial.seeds.size() << " frames=" << trial.frames.size() << " steps=" << trial.ticks << " slices=" << trial.slices
              << " first_seed=" << trial.seeds.front() << '\n';

    if (matrix)
    {
        cpu.activity.start(cpu.engine, trial.frames.size());
        candidate.activity.start(candidate.engine, trial.frames.size());
    }

    std::vector<Reading> reference(trial.slices);
    cpu.run(trial, reference, false, paced);
    candidate.run(trial, reference, true, paced);
    require(!learning || cpu.pairings > 0, "no memory pairings during training");

    if (matrix)
    {
        candidate.activity.compare(cpu.activity, candidate.device().backend);
    }

    auto graph = fbt::load_graph_file(argv[1]);
    require(graph.has_value(), "graph unavailable");
    auto wiring = fbt::looming_wiring(*graph);
    require(wiring.has_value(), "wiring unavailable");
    lifecycle(trial, *graph, *wiring, cpu, candidate, state_only);

    const auto active = candidate.device().backend;
    const auto label  = active == FBT_BACKEND_SCALAR ? "CPU smoke" : backend_name(active) + " vs CPU";
    std::cout << "PASS " << label << " graph=" << graph->checksum << " commands=exact memory=exact canonical=exact"
              << (state_only ? " lifecycle=not_run" : " restored=exact single_reset=exact bulk_reset=exact")
              << " lost_steps=0 validator_peak_mib=" << peak_mib() << '\n';

    return 0;
}
catch (const std::exception &error)
{
    std::cerr << "FAIL " << error.what() << '\n';

    return 1;
}
