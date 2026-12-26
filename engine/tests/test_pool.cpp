#include "brain.hpp"
#include "data_fixture.hpp"
#include "fbt.h"
#include "host_budget.hpp"

#include <gtest/gtest.h>

#include <algorithm>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <limits>
#include <span>
#include <thread>
#include <vector>

TEST(HostBudget, LimitsWorkersEvenWithAnExplicitCount)
{
    EXPECT_EQ(fbt::HostBudget::workers(0, 0, 25), 1u);
    EXPECT_EQ(fbt::HostBudget::workers(2, 0, 25), 1u);
    EXPECT_EQ(fbt::HostBudget::workers(4, 8, 25), 3u);
    EXPECT_EQ(fbt::HostBudget::workers(10, 0, 25), 7u);
    EXPECT_EQ(fbt::HostBudget::workers(24, 0, 25), 18u);
    EXPECT_EQ(fbt::HostBudget::workers(24, 6, 25), 6u);
    EXPECT_EQ(fbt::HostBudget::workers(24, 24, 0), 24u);
}

TEST(HostBudget, ShedsOnlyTheBrainsThatDoNotFitAndTakesThemBack)
{
    constexpr auto everyone = std::numeric_limits<std::uint32_t>::max();
    fbt::HostBudget budget;
    fbt_device device{};
    const auto watch = [&](std::uint32_t batch, float gpu_ms)
    {
        device.batch     = batch;
        device.kernel_ms = gpu_ms;
        for (std::uint32_t steps = 0; steps < 400; steps += 40)
        {
            budget.measure(device, 40, 25);
        }

        return budget.room();
    };

    EXPECT_EQ(watch(20, 15), everyone);
    EXPECT_EQ(watch(20, 30), 10u);
    EXPECT_EQ(watch(10, 14), 10u) << "too close to the budget to take one back";
    EXPECT_EQ(watch(10, 10), 11u);
    EXPECT_EQ(watch(11, 5), 12u);
    EXPECT_EQ(watch(2, 900), 1u) << "the GPU always keeps one so it can measure again";
}

TEST(HostBudget, OneSlowFrameShedsNothing)
{
    fbt::HostBudget budget;
    fbt_device device{};
    device.batch     = 5;
    device.kernel_ms = 30;
    budget.measure(device, 40, 25);
    device.kernel_ms = 10;
    for (int i = 0; i < 9; ++i)
    {
        budget.measure(device, 40, 25);
    }

    EXPECT_GT(budget.room(), 5u);

    device.upload_ms   = 4;
    device.download_ms = 2;
    for (int i = 0; i < 10; ++i)
    {
        budget.measure(device, 40, 25);
    }

    EXPECT_EQ(budget.room(), 4u) << "copies count against the budget";
}

TEST(HostBudget, ChecksWorkingSetAndFreeMemorySeparately)
{
    fbt_device device{};
    device.allocated_bytes = 751;
    EXPECT_TRUE(fbt::HostBudget::out_of_memory(device, 25, 1000));
    device.allocated_bytes = 750;
    EXPECT_FALSE(fbt::HostBudget::out_of_memory(device, 25, 1000));
    device.total_bytes = 16000;
    device.free_bytes  = 3999;
    EXPECT_TRUE(fbt::HostBudget::out_of_memory(device, 25, 0));
    device.free_bytes = 4000;
    EXPECT_FALSE(fbt::HostBudget::out_of_memory(device, 25, 0));
}

class BrainPool : public testing::Test
{
protected:
    void SetUp() override
    {
        const fbt_engine_config config{FBT_ABI_VERSION, FBT_BACKEND_SCALAR, 16, 8, 128};
        ASSERT_EQ(fbt_engine_create(&config, &m_engine), FBT_OK);
        ASSERT_EQ(fbt_graph_load(m_engine, fbt::path_utf8(fbt::test::data_graph_path()).c_str()), FBT_OK);
    }

    void TearDown() override
    {
        if (m_engine)
        {
            EXPECT_EQ(fbt_engine_shutdown(m_engine, 30000), FBT_OK);
        }
    }

    void submit(std::uint64_t update, std::span<const fbt_observation> records, std::uint32_t steps)
    {
        const fbt_frame_header header{update, 9, steps};
        fbt_observation *inputs = nullptr;
        std::uint32_t capacity  = 0;
        ASSERT_EQ(fbt_frame_begin(m_engine, &header, &inputs, &capacity), FBT_OK);
        ASSERT_LE(records.size(), capacity);
        std::copy(records.begin(), records.end(), inputs);
        ASSERT_EQ(fbt_frame_submit(m_engine, static_cast<std::uint32_t>(records.size())), FBT_OK);
    }

    void drain()
    {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(30);
        fbt_stats stats{};
        do
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
            ASSERT_EQ(fbt_stats_read(m_engine, &stats), FBT_OK);
        }
        while (stats.steps_completed != stats.steps_owed && std::chrono::steady_clock::now() < deadline);

        EXPECT_EQ(stats.steps_completed, stats.steps_owed);
        EXPECT_EQ(stats.commands_dropped, 0u);
        EXPECT_EQ(stats.records_rejected, 0u);
        const fbt_command *records = nullptr;
        std::uint32_t count        = 0;
        fbt_poll_status status{};
        ASSERT_EQ(fbt_commands_poll(m_engine, &records, &count, &status), FBT_OK);
        m_commands.assign(records, records + count);
        ASSERT_EQ(fbt_commands_release(m_engine), FBT_OK);
        EXPECT_EQ(status.queued_frames, 0u);
        EXPECT_EQ(status.lag_steps, 0u);
    }

    fbt_engine *m_engine = nullptr;
    std::vector<fbt_command> m_commands;
};

TEST_F(BrainPool, MatchesIsolatedBrainsInBindingOrder)
{
    const fbt_brain_config configs[] = {{80, 6, 401, 1, 0}, {23, 8, 402, 1, 0}, {91, 4, 403, 2, 0}, {35, 3, 404, 1, 0}};
    for (const auto &config: configs)
    {
        ASSERT_EQ(fbt_brain_create(m_engine, &config), FBT_OK);
    }

    const fbt_observation records[] = {{80, 6, 1, 0, FBT_OBSERVATION_CREW, {40, 150, -20, 1, 1, 0}},
        {23, 8, 1, 0, FBT_OBSERVATION_LOOMING, {40, 150, 20, 1}},
        {91, 4, 2, 0, FBT_OBSERVATION_CONTACT, {}},
        {35, 3, 1, 0, FBT_OBSERVATION_CREW, {40, 150, -20, 1, 1, 0}}};

    const fbt_observation reversed[] = {records[3], records[2], records[1], records[0]};
    submit(0, records, 32);
    submit(1, reversed, 32);
    submit(2, {}, 36);
    drain();
    ASSERT_EQ(m_commands.size(), 3 * std::size(configs));
    EXPECT_NE(m_commands[0].slice_spikes, m_commands[3].slice_spikes);

    const auto &graph = fbt::test::data_graph();
    const auto wiring = fbt::looming_wiring(graph);
    ASSERT_TRUE(wiring);
    for (std::size_t i = 0; i < std::size(configs); ++i)
    {
        fbt::Brain isolated(graph, configs[i].seed, *wiring);
        for (std::size_t update = 0; update < 3; ++update)
        {
            const fbt_observation input = update == 2 ? fbt_observation{} : records[i];
            const fbt::LoomingObservation seen{input.values[0], input.values[1], input.values[2], input.values[3]};
            const fbt::CrewStimulus crew{input.values[4], input.values[5], input.kind == FBT_OBSERVATION_CONTACT};
            const auto before   = isolated.network().total_spikes();
            const auto expected = isolated.advance(seen, update == 2 ? 36 : 32, crew);
            const auto &command = m_commands[update * std::size(configs) + i];
            EXPECT_EQ(command.brain_id, configs[i].brain_id);
            EXPECT_EQ(command.sequence, update + 1);
            EXPECT_EQ(command.update_index, update);
            EXPECT_EQ(command.neural_step, isolated.network().step_index());
            EXPECT_EQ(command.slice_spikes, isolated.network().total_spikes() - before);
            EXPECT_EQ(command.giant_fiber_spikes, expected.giant_fiber_spikes);
            EXPECT_EQ(command.turn_spikes[0], expected.turn_left_spikes);
            EXPECT_EQ(command.turn_spikes[1], expected.turn_right_spikes);
            EXPECT_EQ(command.approach, expected.approach);
            EXPECT_EQ(command.act_hz, expected.act_hz);
            EXPECT_EQ(command.turn, expected.turn);
            EXPECT_EQ(command.thrust, expected.thrust);
        }
    }
}

TEST_F(BrainPool, ExcludesEarlierFramesWhenAddingAndRebindingUnderLoad)
{
    const fbt_brain_config first{1, 3, 401, 1, 0};
    const fbt_brain_config second{2, 4, 402, 1, 0};
    ASSERT_EQ(fbt_brain_create(m_engine, &first), FBT_OK);
    ASSERT_EQ(fbt_brain_create(m_engine, &second), FBT_OK);

    const fbt_observation threat[] = {{1, 3, 1, 0, FBT_OBSERVATION_LOOMING, {40, 150, 20, 1}}};
    for (std::uint64_t update = 0; update < 8; ++update)
    {
        submit(update, threat, 32);
    }

    ASSERT_EQ(fbt_brain_release(m_engine, second.brain_id), FBT_OK);
    ASSERT_EQ(fbt_brain_create(m_engine, &second), FBT_OK);
    const fbt_brain_config third{3, 5, 403, 1, 0};
    ASSERT_EQ(fbt_brain_create(m_engine, &third), FBT_OK);
    submit(0, {}, 36);
    drain();

    ASSERT_EQ(m_commands.size(), 11u);
    EXPECT_EQ(m_commands[8].brain_id, first.brain_id);
    EXPECT_EQ(m_commands[8].neural_step, 8 * 32u + 36u);

    for (std::size_t i = 9; i < 11; ++i)
    {
        EXPECT_EQ(m_commands[i].brain_id, i - 7);
        EXPECT_EQ(m_commands[i].neural_step, 36u);
        EXPECT_EQ(m_commands[i].sequence, 1u);
        EXPECT_EQ(m_commands[i].slice_spikes, 0u);
    }
}

TEST_F(BrainPool, ResetDrainsEarlierStepsAndIsolatesTheSelectedBrain)
{
    const fbt_brain_config chosen{0, 3, 401, 4, 0};
    const fbt_brain_config neighbor{8, 5, 402, 2, 0};
    ASSERT_EQ(fbt_brain_create(m_engine, &chosen), FBT_OK);
    ASSERT_EQ(fbt_brain_create(m_engine, &neighbor), FBT_OK);

    const std::vector<fbt_observation> inputs{
        {0, 3, 4, 0, FBT_OBSERVATION_CONTACT, {40, 150, -30, 1, 1, 0}}, {8, 5, 2, 0, FBT_OBSERVATION_CONTACT, {0, 0, 0, 0, 0, 1}}};

    for (std::uint64_t frame = 0; frame < 9; ++frame)
    {
        submit(frame, inputs, 32);
    }

    ASSERT_EQ(fbt_brain_reset(m_engine, chosen.brain_id), FBT_OK);
    fbt_memory reset{};
    ASSERT_EQ(fbt_memory_read(m_engine, chosen.brain_id, &reset), FBT_OK);
    EXPECT_EQ(reset.step, 0u);
    EXPECT_EQ(reset.modified, 0u);
    EXPECT_EQ(reset.eligible, 1342u);
    submit(9, inputs, 32);
    drain();
    ASSERT_EQ(m_commands.size(), 11u);
    const auto &graph = fbt::test::data_graph();
    const auto wiring = fbt::looming_wiring(graph);
    ASSERT_TRUE(wiring);
    fbt::Brain isolated(graph, neighbor.seed, *wiring);
    for (std::size_t frame = 0; frame < 10; ++frame)
    {
        const auto before   = isolated.network().total_spikes();
        const auto expected = isolated.advance({}, 32, {0, 1, true});
        const auto &command = m_commands[frame == 9 ? 10 : frame];
        EXPECT_EQ(command.brain_id, neighbor.brain_id);
        EXPECT_EQ(command.sequence, frame + 1);
        EXPECT_EQ(command.neural_step, (frame + 1) * 32);
        EXPECT_EQ(command.slice_spikes, isolated.network().total_spikes() - before);
        EXPECT_EQ(command.approach, expected.approach);
        EXPECT_EQ(command.act_hz, expected.act_hz);
        EXPECT_EQ(command.thrust, expected.thrust);
        EXPECT_EQ(command.turn, expected.turn);
    }

    const auto &command = m_commands[9];
    EXPECT_EQ(command.brain_id, chosen.brain_id);
    EXPECT_EQ(command.body_handle, chosen.body_handle);
    EXPECT_EQ(command.binding_version, chosen.binding_version);
    EXPECT_EQ(command.update_index, 9u);
    EXPECT_EQ(command.sequence, 1u);
    EXPECT_EQ(command.neural_step, 32u);
    fbt::Brain fresh(graph, chosen.seed, *wiring);
    const auto expected = fresh.advance({40, 150, -30, 1}, 32, {1, 0, true});
    EXPECT_EQ(command.slice_spikes, fresh.network().total_spikes());
    EXPECT_EQ(command.approach, expected.approach);
    EXPECT_EQ(command.act_hz, expected.act_hz);
    EXPECT_EQ(command.thrust, expected.thrust);
    EXPECT_EQ(command.turn, expected.turn);
}

TEST_F(BrainPool, RepeatedBulkResetReplaysEachSeedAndKeepsMuteAndBindings)
{
    ASSERT_EQ(fbt_brains_reset_all(m_engine), FBT_OK);
    const fbt_brain_config first{21, 3, 4105, 7, 0};
    const fbt_brain_config second{75, 8, 714, 9, 0};
    ASSERT_EQ(fbt_brain_create(m_engine, &first), FBT_OK);
    ASSERT_EQ(fbt_brain_create(m_engine, &second), FBT_OK);
    ASSERT_EQ(fbt_channel_mute(m_engine, second.brain_id, 1), FBT_OK);

    const std::vector<fbt_observation> inputs{
        {75, 8, 9, 0, FBT_OBSERVATION_CONTACT, {40, 150, -30, 1, 1, 0}}, {21, 3, 7, 0, FBT_OBSERVATION_CONTACT, {40, 150, -30, 1, 1, 0}}};

    std::vector<fbt_command> baseline;
    for (unsigned trial = 0; trial < 4; ++trial)
    {
        if (trial != 0)
        {
            submit(169, inputs, 232);
            ASSERT_EQ(fbt_brains_reset_all(m_engine), FBT_OK);
            ASSERT_EQ(fbt_brains_reset_all(m_engine), FBT_OK);
            drain();
            ASSERT_TRUE(m_commands.empty());
        }

        for (unsigned frame = 0; frame < 12; ++frame)
        {
            submit(frame, frame == 7 ? std::span<const fbt_observation>{} : std::span<const fbt_observation>(inputs), frame % 3 == 2 ? 36 : 32);
        }

        drain();
        ASSERT_EQ(m_commands.size(), 24u);
        EXPECT_EQ(m_commands[0].brain_id, first.brain_id);
        EXPECT_EQ(m_commands[1].brain_id, second.brain_id);
        EXPECT_EQ(m_commands[1].flags, FBT_COMMAND_FLAG_MUTED);
        EXPECT_NE(m_commands[0].slice_spikes, m_commands[1].slice_spikes);
        EXPECT_EQ(m_commands.front().sequence, 1u);
        EXPECT_EQ(m_commands.back().neural_step, 400u);
        if (trial == 0)
        {
            baseline = m_commands;
            continue;
        }

        for (std::size_t i = 0; i < baseline.size(); ++i)
        {
            auto &command         = m_commands[i];
            command.slice_wall_ms = baseline[i].slice_wall_ms;
            EXPECT_EQ(std::memcmp(&command, &baseline[i], sizeof(command)), 0) << i;
        }
    }
}

TEST_F(BrainPool, ResetHonorsBorrowedBuffersAndRejectsMissingBindings)
{
    EXPECT_EQ(fbt_brain_reset(nullptr, 1), FBT_BAD_HANDLE);
    EXPECT_EQ(fbt_brains_reset_all(nullptr), FBT_BAD_HANDLE);
    EXPECT_EQ(fbt_brain_reset(m_engine, 1), FBT_BAD_ARGUMENT);
    const fbt_brain_config first{1, 6, 790, 1, 0};
    ASSERT_EQ(fbt_brain_create(m_engine, &first), FBT_OK);

    const fbt_frame_header header{1, 1, 32};
    fbt_observation *inputs = nullptr;
    std::uint32_t capacity  = 0;
    ASSERT_EQ(fbt_frame_begin(m_engine, &header, &inputs, &capacity), FBT_OK);
    EXPECT_EQ(fbt_brain_reset(m_engine, 1), FBT_WRONG_STATE);
    EXPECT_EQ(fbt_brains_reset_all(m_engine), FBT_WRONG_STATE);
    *inputs = {1, 6, 1, 0, FBT_OBSERVATION_CONTACT, {}};
    ASSERT_EQ(fbt_frame_submit(m_engine, 1), FBT_OK);
    drain();
    ASSERT_EQ(m_commands.size(), 1u);
    EXPECT_GT(m_commands.front().slice_spikes, 0u);

    const fbt_command *commands = nullptr;
    fbt_poll_status status{};
    std::uint32_t count = 0;
    ASSERT_EQ(fbt_commands_poll(m_engine, &commands, &count, &status), FBT_OK);
    EXPECT_EQ(fbt_brain_reset(m_engine, 1), FBT_WRONG_STATE);
    EXPECT_EQ(fbt_brains_reset_all(m_engine), FBT_WRONG_STATE);
    ASSERT_EQ(fbt_commands_release(m_engine), FBT_OK);

    ASSERT_EQ(fbt_brain_release(m_engine, 1), FBT_OK);
    EXPECT_EQ(fbt_brain_reset(m_engine, 1), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_brains_reset_all(m_engine), FBT_OK);
}
