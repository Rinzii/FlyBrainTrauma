#include "data_fixture.hpp"
#include "fbt.h"
#include "helper_engine.hpp"

#include <ccmath/math/basic/fabs.hpp>

#include <gtest/gtest.h>

#include <chrono>
#include <csignal>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <sys/wait.h>
#include <thread>

using fbt::helper::HelperEngine;
using fbt::helper::Link;

namespace
{
    constexpr std::uint32_t brains = 3;
    constexpr std::uint32_t steps  = 32;

    fbt_engine_config config(std::uint32_t backend = FBT_BACKEND_SCALAR) { return {FBT_ABI_VERSION, backend, 4, 8, 256}; }

    template<typename Record>
    std::vector<std::byte> bytes_of(const Record &record)
    {
        const auto raw = std::as_bytes(std::span(&record, 1));
        return {raw.begin(), raw.end()};
    }

    struct Outcome
    {
        std::vector<std::vector<std::byte>> commands;
        std::vector<std::vector<std::byte>> memories;
        std::vector<std::vector<std::byte>> states;

        bool operator==(const Outcome &) const = default;
    };

    template<typename Engine>
    void populate(Engine &engine)
    {
        ASSERT_EQ(engine.load_graph(fbt::path_utf8(fbt::test::data_graph_path()).c_str()), FBT_OK);
        for (std::uint64_t id = 1; id <= brains; ++id)
        {
            ASSERT_EQ(engine.create_brain({id, id + 100, 7000 + id, 1, 0}), FBT_OK);
        }
    }

    template<typename Engine>
    std::uint64_t collect(Engine &engine, Outcome *outcome = nullptr)
    {
        const fbt_command *commands = nullptr;
        std::uint32_t count         = 0;
        fbt_poll_status status{};
        EXPECT_EQ(engine.poll(&commands, &count, &status), FBT_OK);
        for (auto command: std::span(commands, count))
        {
            command.slice_wall_ms = 0;
            if (outcome)
            {
                outcome->commands.push_back(bytes_of(command));
            }
        }

        EXPECT_EQ(engine.release_commands(), FBT_OK);
        return status.lag_steps;
    }

    template<typename Engine>
    void finish(Engine &engine, Outcome *outcome = nullptr)
    {
        while (collect(engine, outcome) > 0)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }
    }

    void fill(std::span<fbt_observation> records, std::span<fbt_experience> experiences, std::uint64_t frame)
    {
        for (std::uint64_t i = 0; i < brains; ++i)
        {
            const bool left = (frame / 5 + i) % 2 == 0;
            records[i]     = {i + 1, i + 101, 1, 0, FBT_OBSERVATION_CREW, {40.0f, 150.0f, left ? -30.0f : 30.0f, 1.0f, left ? 1.0f : 0.0f, left ? 0.0f : 1.0f}};
            experiences[i] = {left ? 3u : 5u, left ? 5u : 3u, frame % 7 == 3 ? 3u : 0u, frame % 11 == 6 ? 3u : 0u, 0};
        }
    }

    template<typename Engine>
    void run_frame(Engine &engine, std::uint64_t frame)
    {
        fbt_observation *records    = nullptr;
        fbt_experience *experiences = nullptr;
        std::uint32_t capacity      = 0;
        ASSERT_EQ(engine.frame_begin({frame, 1, steps}, &records, &capacity, true), FBT_OK);
        ASSERT_EQ(engine.experiences(&experiences), FBT_OK);
        fill({records, capacity}, {experiences, capacity}, frame);
        ASSERT_EQ(engine.frame_submit(brains), FBT_OK);
    }

    template<typename Engine>
    std::vector<std::byte> state_of(Engine &engine, std::uint64_t id)
    {
        const auto save = std::make_shared<fbt::Snapshot>();
        EXPECT_EQ(engine.snapshot(id, save), FBT_OK);
        while (save->status.load() == FBT_CAPACITY)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }

        EXPECT_EQ(save->status.load(), FBT_OK);
        return save->bytes;
    }

    template<typename Engine>
    Outcome play(Engine &engine)
    {
        Outcome outcome;
        populate(engine);
        for (std::uint64_t frame = 0; frame < 60; ++frame)
        {
            collect(engine, &outcome);
            run_frame(engine, frame);
        }

        finish(engine, &outcome);
        for (std::uint64_t id = 1; id <= brains; ++id)
        {
            fbt_memory memory{};
            EXPECT_EQ(engine.memory(id, &memory), FBT_OK);
            outcome.memories.push_back(bytes_of(memory));
            outcome.states.push_back(state_of(engine, id));
        }

        EXPECT_TRUE(engine.stop(30000));
        return outcome;
    }

    const Outcome &expected()
    {
        static const Outcome outcome = []
        {
            fbt::Engine engine(config());
            return play(engine);
        }();
        return outcome;
    }

    bool gone(pid_t process)
    {
        for (int i = 0; i < 5000; ++i)
        {
            if (kill(process, 0) != 0)
            {
                return true;
            }

            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }

        return false;
    }

    void kill_helper(const std::shared_ptr<Link> &link)
    {
        ASSERT_EQ(kill(link->process(), SIGKILL), 0);
        while (link->alive())
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }
    }

    class Helper : public testing::Test
    {
    protected:
        void SetUp() override { Link::program() = FBT_HELPER_PATH; }
    };
}

TEST_F(Helper, GivesTheSameBrainsAsTheEngine)
{
    HelperEngine engine(config());
    ASSERT_NE(engine.link(), nullptr);

    const auto outcome = play(engine);
    EXPECT_EQ(outcome.commands.size(), 60u * brains);
    EXPECT_EQ(outcome, expected());
}

TEST_F(Helper, GivesTheSameBrainsOnMetal)
{
    HelperEngine engine(config(FBT_BACKEND_METAL));
    ASSERT_NE(engine.link(), nullptr);

    const auto outcome = play(engine);
    EXPECT_EQ(outcome, expected());
}

TEST_F(Helper, AnEmptyQueueMeansEveryCommandIsHere)
{
    HelperEngine engine(config());
    populate(engine);
    for (std::uint64_t frame = 0; frame < 300; ++frame)
    {
        run_frame(engine, frame);
        const fbt_command *commands = nullptr;
        std::uint32_t count         = 0;
        fbt_poll_status status{};
        do
        {
            ASSERT_EQ(engine.poll(&commands, &count, &status), FBT_OK);
            ASSERT_EQ(engine.release_commands(), FBT_OK);
        } while (status.queued_frames != 0);

        ASSERT_EQ(status.lag_steps, 0u) << "frame " << frame;
        ASSERT_EQ(count, brains) << "frame " << frame;
    }
}

TEST_F(Helper, RebuildsBrainsWhenTheProcessDies)
{
    HelperEngine engine(config());
    populate(engine);
    ASSERT_EQ(engine.mute(2, true), FBT_OK);
    std::uint64_t frame = 0;
    for (; frame < 20; ++frame)
    {
        run_frame(engine, frame);
    }

    const auto saved = state_of(engine, 1);
    for (int life = 1; life < 4; ++life)
    {
        ASSERT_NE(engine.link(), nullptr) << life;
        run_frame(engine, frame++);
        kill_helper(engine.link());
        EXPECT_EQ(state_of(engine, 1), saved) << life;

        fbt_memory memory{};
        EXPECT_EQ(engine.memory(brains, &memory), FBT_OK);
        run_frame(engine, frame++);
        finish(engine);
        ASSERT_TRUE(engine.reset(brains) == FBT_OK);

        fbt_stats stats{};
        ASSERT_EQ(engine.stats(stats), FBT_OK);
        EXPECT_EQ(stats.frames_submitted, frame);
        EXPECT_EQ(stats.steps_owed, frame * steps);
        EXPECT_EQ(stats.steps_completed, stats.steps_owed);

        const auto restored = std::make_shared<fbt::Snapshot>();
        restored->loading   = true;
        ASSERT_EQ(engine.snapshot(1, restored), FBT_OK);
        fbt::helper::Remote remote;
        remote.attach(engine.link(), restored->ticket);
        if (remote.attached())
        {
            ASSERT_EQ(remote.decode(*restored, saved), FBT_OK);
            ASSERT_EQ(engine.install(restored), FBT_OK);
            EXPECT_EQ(state_of(engine, 1), saved);
        }
    }

    EXPECT_EQ(engine.link(), nullptr) << "restarts are bounded";
    run_frame(engine, frame);
    finish(engine);
    EXPECT_TRUE(engine.stop(30000));
}

TEST_F(Helper, ASaveNeverHoldsAnotherBrain)
{
    HelperEngine engine(config());
    populate(engine);
    for (std::uint64_t round = 0; round < 40; ++round)
    {
        run_frame(engine, round);
        for (int i = 0; i < 2; ++i)
        {
            const auto dropped = std::make_shared<fbt::Snapshot>();
            ASSERT_EQ(engine.snapshot(1, dropped), FBT_OK);
            fbt::helper::Remote remote;
            remote.attach(engine.link(), dropped->ticket);
        }

        std::uint64_t seed = 0;
        const auto state   = state_of(engine, 2);
        std::memcpy(&seed, state.data() + 16, sizeof(seed));
        ASSERT_EQ(seed, 7002u) << round;
        finish(engine);
    }
}

TEST_F(Helper, AHungProcessIsGivenUpOn)
{
    const auto link = Link::start(256);
    ASSERT_NE(link, nullptr);
    ASSERT_EQ(kill(link->process(), SIGSTOP), 0);
    link->wait_for(1, std::chrono::milliseconds(200));
    EXPECT_FALSE(link->alive());
}

TEST_F(Helper, DyingInsideAFrameLosesOnlyThatFrame)
{
    HelperEngine engine(config());
    populate(engine);
    for (std::uint64_t life = 0; life < 3; ++life)
    {
        fbt_observation *records    = nullptr;
        fbt_experience *experiences = nullptr;
        std::uint32_t capacity      = 0;
        ASSERT_EQ(engine.frame_begin({life * 2, 1, steps}, &records, &capacity), FBT_OK);
        kill_helper(engine.link());

        fbt_memory memory{};
        EXPECT_EQ(engine.memory(1, &memory), FBT_OK);
        ASSERT_EQ(engine.experiences(&experiences), FBT_OK);
        fill({records, capacity}, {experiences, capacity}, life);
        ASSERT_EQ(engine.frame_submit(brains), FBT_OK);
        run_frame(engine, life * 2 + 1);
        finish(engine);
    }

    fbt_stats stats{};
    ASSERT_EQ(engine.stats(stats), FBT_OK);
    EXPECT_EQ(stats.frames_submitted, 6u);
    EXPECT_EQ(stats.steps_completed, 6u * steps);
    EXPECT_TRUE(engine.stop(30000));
}

TEST_F(Helper, WorksInProcessWithoutAHelper)
{
    const auto script = std::filesystem::temp_directory_path() / ("fbt-other-build-" + std::to_string(getpid()));
    std::ofstream(script) << "#!/bin/sh\nexec cat <&0 >&0\n";
    for (const auto &program: {std::string("/nowhere/fbt_helper"), std::string("/usr/bin/true"), script.string()})
    {
        Link::program() = program;
        HelperEngine engine(config());
        EXPECT_EQ(engine.link(), nullptr) << program;
        EXPECT_EQ(play(engine), expected()) << program;
    }

    std::filesystem::remove(script);
}

TEST_F(Helper, LeavesNoProcessBehind)
{
    pid_t process = 0;
    {
        HelperEngine engine(config());
        process = engine.link()->process();
        ASSERT_EQ(kill(process, 0), 0);
    }

    EXPECT_NE(kill(process, 0), 0);

    int report[2];
    ASSERT_EQ(pipe(report), 0);
    const auto parent = fork();
    if (parent == 0)
    {
        HelperEngine engine(config());
        populate(engine);
        const auto helper                = engine.link()->process();
        [[maybe_unused]] const auto sent = write(report[1], &helper, sizeof(helper));
        pause();
    }

    ASSERT_EQ(read(report[0], &process, sizeof(process)), static_cast<ssize_t>(sizeof(process)));
    ASSERT_EQ(kill(process, 0), 0);
    kill(parent, SIGKILL);
    waitpid(parent, nullptr, 0);
    EXPECT_TRUE(gone(process));
}

TEST_F(Helper, CarriesSnapshotsActivityAndCorrelation)
{
    const auto settings = config();
    fbt_engine *engine  = nullptr;
    ASSERT_EQ(fbt_engine_create(&settings, &engine), FBT_OK);
    ASSERT_EQ(fbt_graph_load(engine, fbt::path_utf8(fbt::test::data_graph_path()).c_str()), FBT_OK);
    const fbt_brain_config brain{1, 101, 7001, 1, 0};
    ASSERT_EQ(fbt_brain_create(engine, &brain), FBT_OK);
    const auto link = Link::newest();
    ASSERT_NE(link, nullptr);

    std::array<std::int64_t, 16> cells{};
    std::array<std::uint32_t, 16> counts{};
    fbt_activity *activity = nullptr;
    ASSERT_EQ(fbt_activity_start(engine, 1, 16, cells.data(), &activity), FBT_OK);
    EXPECT_NE(cells[0], 0);

    const fbt_frame_header header{0, 1, steps};
    fbt_observation *records = nullptr;
    std::uint32_t capacity   = 0;
    ASSERT_EQ(fbt_frame_begin(engine, &header, &records, &capacity), FBT_OK);
    ASSERT_EQ(fbt_frame_submit(engine, 0), FBT_OK);

    fbt_snapshot *save         = nullptr;
    const std::uint8_t *source = nullptr;
    std::uint32_t size         = 0;
    ASSERT_EQ(fbt_snapshot_start(engine, 1, 0, &save), FBT_OK);
    while (fbt_snapshot_read(save, &source, &size) == FBT_CAPACITY)
    {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    ASSERT_GT(size, 0u);
    std::uint64_t step   = 0;
    std::uint32_t taken  = 0;
    std::uint32_t missed = 0;
    ASSERT_EQ(fbt_activity_read(activity, counts.data(), 16, &step, &taken, &missed), FBT_OK);
    EXPECT_EQ(taken, steps);
    EXPECT_EQ(fbt_activity_read(activity, counts.data(), 16, &step, &taken, &missed), FBT_CAPACITY);

    std::vector<std::uint8_t> damaged(source, source + size);
    damaged[0] ^= 0x55;
    fbt_snapshot *load = nullptr;
    ASSERT_EQ(fbt_snapshot_start(engine, 1, 1, &load), FBT_OK);
    EXPECT_EQ(fbt_snapshot_install(engine, load), FBT_WRONG_STATE);
    EXPECT_EQ(fbt_snapshot_decode(load, damaged.data(), size), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_snapshot_decode(load, source, size), FBT_OK);
    EXPECT_EQ(fbt_snapshot_install(engine, load), FBT_OK);
    EXPECT_EQ(fbt_snapshot_install(engine, load), FBT_WRONG_STATE);
    fbt_snapshot_free(load);

    std::vector<float> readings(8 * 64);
    for (std::size_t i = 0; i < readings.size(); ++i)
    {
        readings[i] = static_cast<float>((i * i * 31 + i * 7) % 101);
    }

    std::array<float, 64> matrix{};
    std::array<float, 64> plain{};
    std::uint32_t used = 0;
    ASSERT_EQ(fbt_correlate(FBT_BACKEND_SCALAR, readings.data(), 8, 64, matrix.data(), &used), FBT_OK);
    ASSERT_EQ(fbt::activity::correlate(FBT_BACKEND_SCALAR, readings.data(), 8, 64, plain.data(), used), FBT_OK);
    for (std::size_t i = 0; i < plain.size(); ++i)
    {
        EXPECT_LT(ccm::abs(matrix[i] - plain[i]), 0.00002f) << i;
    }

    EXPECT_EQ(fbt_correlate(FBT_BACKEND_SCALAR, readings.data(), 8, 1, matrix.data(), &used), FBT_BAD_ARGUMENT);

    ASSERT_EQ(fbt_snapshot_start(engine, 1, 1, &load), FBT_OK);
    kill_helper(link);
    EXPECT_EQ(fbt_activity_read(activity, counts.data(), 16, &step, &taken, &missed), FBT_WRONG_STATE);
    EXPECT_EQ(fbt_correlate(FBT_BACKEND_SCALAR, readings.data(), 8, 64, matrix.data(), &used), FBT_OK);
    EXPECT_EQ(fbt_snapshot_decode(load, source, size), FBT_OK);
    EXPECT_EQ(fbt_snapshot_install(engine, load), FBT_OK);

    fbt_snapshot_free(load);
    fbt_snapshot_free(save);
    fbt_activity_free(activity);
    EXPECT_EQ(fbt_engine_shutdown(engine, 30000), FBT_OK);
}
