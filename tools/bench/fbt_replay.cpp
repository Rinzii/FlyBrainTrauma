#include "brain.hpp"
#include "checkpoint.hpp"
#include "fbt.h"
#include "graph.hpp"

#include <algorithm>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <fstream>
#include <iostream>
#include <memory>
#include <ranges>
#include <span>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

namespace
{
    using Clock = std::chrono::steady_clock;

    void require(bool condition, std::string_view message)
    {
        if (!condition)
        {
            throw std::runtime_error(std::string(message));
        }
    }

    void check(fbt_status status) { require(status == FBT_OK, "engine rejected replay"); }

    template<class T>
    void read(std::span<const std::byte> &file, std::span<T> values)
    {
        require(file.size() >= values.size_bytes(), "truncated replay");
        if (!values.empty())
        {
            std::memcpy(values.data(), file.data(), values.size_bytes());
        }

        file = file.subspan(values.size_bytes());
    }

    template<class T>
    T next(std::span<const std::byte> &file)
    {
        T value{};
        read(file, std::span(&value, 1));
        return value;
    }

    struct Frame
    {
        fbt_frame_header header;
        std::vector<std::uint64_t> seeds;
        std::vector<fbt_observation> observations;
        std::vector<fbt_experience> experiences;

        void load(std::span<const std::byte> &file, std::string_view variant)
        {
            header       = next<fbt_frame_header>(file);
            auto size    = next<std::uint32_t>(file);
            auto present = next<std::uint32_t>(file);
            require(size > 0 && size <= 512 && present <= size && header.steps_owed <= FBT_MAX_STEPS_PER_FRAME, "bad batch");

            seeds.resize(size);
            observations.resize(present);
            experiences.resize(present);
            read(file, std::span(seeds));
            read(file, std::span(observations));
            read(file, std::span(experiences));

            std::uint64_t previous = 0;
            for (std::size_t i = 0; i < observations.size(); ++i)
            {
                auto &record = observations[i];
                auto &input  = experiences[i];
                require(record.brain_id > previous && record.brain_id <= size, "noncontinuous identity");
                previous = record.brain_id;
                if (variant == "frozen")
                {
                    input.freeze = 1;
                }
                else if (variant == "no-contact" && record.kind == FBT_OBSERVATION_CONTACT)
                {
                    record.kind = FBT_OBSERVATION_CREW;
                }
                else if (variant == "no-approach")
                {
                    record.values[4] = record.values[5] = 0;
                }
                else if (variant == "no-memory")
                {
                    input = {};
                }
                else if (variant == "no-teaching")
                {
                    input.reward = input.punishment = 0;
                }
                else if (variant == "quiet")
                {
                    input       = {};
                    record.kind = FBT_OBSERVATION_LOOMING;
                    std::ranges::fill(record.values, 0.0f);
                }
            }
        }
    };

    struct Replay
    {
        std::uint64_t hash     = fbt::fnv_offset_basis;
        std::uint64_t spikes   = 0;
        std::uint64_t consumed = 0;
        std::uint64_t cells    = 0;
        std::uint64_t steps    = 0;
        fbt_engine *engine     = nullptr;
        std::vector<std::unique_ptr<fbt::Brain>> brains;

        ~Replay()
        {
            if (engine)
            {
                fbt_engine_shutdown(engine, 60000);
            }
        }

        template<class T>
        void fold(T value)
        {
            hash = fbt::fnv1a(std::as_bytes(std::span(&value, 1)), hash);
        }

        void motor(float thrust, float turn, float seek, float act, std::uint32_t gf, std::uint32_t left, std::uint32_t right, std::uint32_t count)
        {
            fold(thrust);
            fold(turn);
            fold(seek);
            fold(act);
            fold(gf);
            fold(left);
            fold(right);
            fold(count);
            spikes += count;
        }

        void serial(const Frame &frame)
        {
            std::size_t used = 0;
            for (std::size_t i = 0; i < brains.size(); ++i)
            {
                fbt::LoomingObservation observation;
                fbt::CrewStimulus crew;
                if (used < frame.observations.size() && frame.observations[used].brain_id == i + 1)
                {
                    const auto &record = frame.observations[used];
                    const auto &exp    = frame.experiences[used++];
                    const auto &v      = record.values;
                    observation        = {v[0], v[1], v[2], v[3]};
                    crew               = {v[4], v[5], record.kind == FBT_OBSERVATION_CONTACT, {{exp.left, exp.right}, exp.reward, exp.punishment, !exp.freeze}};
                }

                auto &brain     = *brains[i];
                const auto &net = brain.network();
                auto before     = net.total_spikes();
                auto slice      = brain.advance(observation, frame.header.steps_owed, crew);
                motor(slice.thrust,
                    slice.turn,
                    slice.approach,
                    slice.act_hz,
                    slice.giant_fiber_spikes,
                    slice.turn_left_spikes,
                    slice.turn_right_spikes,
                    static_cast<std::uint32_t>(net.total_spikes() - before));
                cells += net.active_count();
            }
        }

        void pool(const Frame &frame)
        {
            fbt_observation *observations = nullptr;
            fbt_experience *inputs        = nullptr;
            std::uint32_t capacity        = 0;
            check(fbt_frame_begin(engine, &frame.header, &observations, &capacity));
            require(capacity >= frame.observations.size(), "observation capacity");
            check(fbt_frame_experiences(engine, &inputs));
            std::ranges::copy(frame.observations, observations);
            std::ranges::copy(frame.experiences, inputs);
            check(fbt_frame_submit(engine, static_cast<std::uint32_t>(frame.observations.size())));

            for (;;)
            {
                const fbt_command *commands = nullptr;
                fbt_poll_status status{};
                std::uint32_t count = 0;
                check(fbt_commands_poll(engine, &commands, &count, &status));
                if (status.queued_frames == 0)
                {
                    require(count == frame.seeds.size() && status.lag_steps == 0, "incomplete replay");
                    for (std::uint32_t i = 0; i < count; ++i)
                    {
                        const auto &c = commands[i];
                        require(
                            c.brain_id == i + 1 && c.update_index == frame.header.update_index && c.slice_steps == frame.header.steps_owed, "wrong command");
                        motor(c.thrust, c.turn, c.approach, c.act_hz, c.giant_fiber_spikes, c.turn_spikes[0], c.turn_spikes[1], c.slice_spikes);
                    }

                    check(fbt_commands_release(engine));
                    break;
                }

                check(fbt_commands_release(engine));
                std::this_thread::yield();
            }
        }
    };
}

int main(int argc, char **argv)
try
{
    require(argc >= 5, "fbt_replay graph.fbg input.bin serial|pool live|frozen|quiet|no-contact|no-approach|no-memory|no-teaching [limit] [trace.csv]");
    const std::string_view implementation = argv[3];
    const std::string_view variant        = argv[4];
    require(implementation == "serial" || implementation == "pool", "invalid implementation");
    require(variant == "live" || variant == "frozen" || variant == "quiet" || variant == "no-contact" || variant == "no-approach" || variant == "no-memory" ||
                variant == "no-teaching",
        "invalid variant");

    auto source = fbt::read_file(argv[2]);
    require(source.has_value() && source->size() > 8 && !std::memcmp(source->data(), "FBTPLAY1", 8), "invalid capture");
    auto bytes = std::span<const std::byte>(*source).subspan(8);
    auto graph = fbt::load_graph_file(argv[1]);
    require(graph.has_value(), "graph unavailable");
    auto wiring = fbt::looming_wiring(*graph);
    require(wiring.has_value(), "invalid wiring");
    Replay run;
    if (implementation == "pool")
    {
        const fbt_engine_config config{FBT_ABI_VERSION, FBT_BACKEND_SCALAR, 2, 512, 2048};
        check(fbt_engine_create(&config, &run.engine));
        check(fbt_graph_load(run.engine, argv[1]));
    }

    std::ofstream trace;
    if (argc > 6)
    {
        trace.open(argv[6], std::ios::noreplace);
        require(trace.good(), "trace unavailable");
        trace << "tick,ns,steps,brains,active,spikes,digest\n";
    }

    Frame frame;
    std::vector<std::uint64_t> seeds;
    auto limit = argc > 5 ? std::stoull(argv[5]) : UINT64_MAX;
    auto start = Clock::now();
    while (!bytes.empty() && run.consumed < limit)
    {
        frame.load(bytes, variant);
        require(frame.header.update_index == run.consumed && frame.seeds.size() >= seeds.size() &&
                    std::ranges::equal(seeds, frame.seeds | std::views::take(seeds.size())),
            "changed binding or missing frame");

        while (seeds.size() < frame.seeds.size())
        {
            auto id   = seeds.size() + 1;
            auto seed = frame.seeds[id - 1];
            seeds.push_back(seed);
            if (run.engine)
            {
                const fbt_brain_config config{id, id, seed, 1, 0};
                check(fbt_brain_create(run.engine, &config));
            }
            else
            {
                run.brains.push_back(std::make_unique<fbt::Brain>(*graph, seed, *wiring));
            }
        }

        const auto before = Clock::now();
        auto prior        = run.spikes;
        run.cells         = 0;
        if (run.engine)
        {
            run.pool(frame);
        }
        else
        {
            run.serial(frame);
        }

        run.steps += frame.header.steps_owed;
        const auto ns = std::chrono::duration_cast<std::chrono::nanoseconds>(Clock::now() - before).count();
        if (trace.is_open())
        {
            trace << run.consumed << ',' << ns << ',' << run.steps << ',' << seeds.size() << ',' << run.cells << ',' << run.spikes - prior << ',' << run.hash
                  << '\n';
        }

        ++run.consumed;
    }

    const auto wall = std::chrono::duration<double>(Clock::now() - start).count();
    require(run.consumed != 0, "empty run");
    std::uint64_t state = fbt::fnv_offset_basis;
    if (run.engine)
    {
        fbt_stats stats{};
        check(fbt_stats_read(run.engine, &stats));
        require(stats.steps_owed == run.steps && stats.steps_completed == run.steps && stats.commands_dropped == 0 && stats.records_rejected == 0, "lost work");

        for (std::size_t i = 1; i <= seeds.size(); ++i)
        {
            fbt_snapshot *snapshot = nullptr;
            check(fbt_snapshot_start(run.engine, i, 0, &snapshot));
            const std::uint8_t *storage = nullptr;
            std::uint32_t length        = 0;
            fbt_status status;
            while ((status = fbt_snapshot_read(snapshot, &storage, &length)) == FBT_CAPACITY)
            {
                std::this_thread::yield();
            }

            check(status);
            state = fbt::fnv1a(std::as_bytes(std::span(storage, length)), state);
            fbt_snapshot_free(snapshot);
        }
    }
    else
    {
        for (auto &brain: run.brains)
        {
            state = fbt::fnv1a(fbt::Checkpoint::capture(*brain), state);
        }
    }

    std::cout << implementation << ',' << variant << ',' << seeds.size() << ',' << run.consumed << ',' << run.steps << ',' << run.spikes << ',' << run.hash
              << ',' << state << ',' << wall << ',' << static_cast<double>(run.steps) / (2000 * wall) << '\n';
    return 0;
}
catch (const std::exception &error)
{
    std::cerr << error.what() << '\n';
    return 1;
}
