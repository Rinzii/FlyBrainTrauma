#include "brain.hpp"
#include "data_fixture.hpp"
#include "fbt.h"

#include <gtest/gtest.h>

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <limits>
#include <memory>
#include <print>
#include <thread>
#include <vector>

using fbt::test::data_graph_path;

namespace
{
    constexpr std::uint64_t brain_id    = 1;
    constexpr std::uint64_t body_handle = 7;
    constexpr std::uint32_t binding     = 1;
    constexpr std::uint32_t slice_steps = FBT_MAX_STEPS_PER_FRAME;

    using milliseconds = std::chrono::duration<double, std::milli>;
}

class RealEngine : public testing::Test
{
protected:
    void SetUp() override
    {
        ASSERT_FALSE(data_graph_path().empty()) << "usage: fbt_data_tests [gtest flags] <graph.fbg>";
        const fbt_engine_config config{FBT_ABI_VERSION, FBT_BACKEND_SCALAR, 4, 8, 16};
        ASSERT_EQ(fbt_engine_create(&config, &m_engine), FBT_OK);
        ASSERT_EQ(fbt_graph_load(m_engine, data_graph_path().string().c_str()), FBT_OK);
        const fbt_brain_config brain{brain_id, body_handle, 20260903, binding, 0};
        const auto start = std::chrono::steady_clock::now();
        ASSERT_EQ(fbt_brain_create(m_engine, &brain), FBT_OK);
        std::println("brain create {:.1f} ms", milliseconds(std::chrono::steady_clock::now() - start).count());
    }

    void TearDown() override
    {
        if (m_engine != nullptr)
        {
            EXPECT_EQ(fbt_engine_shutdown(m_engine, 30000), FBT_OK);
        }
    }

    fbt_stats stats_after_one_slice()
    {
        fbt_stats stats{};
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(30);
        do
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
            EXPECT_EQ(fbt_stats_read(m_engine, &stats), FBT_OK);
        }
        while (stats.steps_completed < slice_steps && std::chrono::steady_clock::now() < deadline);

        return stats;
    }

    fbt_status submit(std::uint64_t update)
    {
        const fbt_frame_header header{update, 1, slice_steps};
        fbt_observation *records = nullptr;
        std::uint32_t capacity   = 0;
        const fbt_status begun   = fbt_frame_begin(m_engine, &header, &records, &capacity);
        if (begun != FBT_OK)
        {
            return begun;
        }

        records[0] = {brain_id, body_handle, binding, 0, FBT_OBSERVATION_LOOMING, {40.0f, 150.0f, 20.0f, 1.0f, 0.0f, 0.0f}};

        return fbt_frame_submit(m_engine, 1);
    }

    fbt_engine *m_engine = nullptr;
};

TEST_F(RealEngine, PerUpdateCallsReturnWhileTheWorkerIsBusy)
{
    const auto start = std::chrono::steady_clock::now();
    ASSERT_EQ(submit(0), FBT_OK);
    ASSERT_EQ(submit(1), FBT_OK);
    const fbt_command *records = nullptr;
    std::uint32_t count        = 0;
    fbt_poll_status status{};
    ASSERT_EQ(fbt_commands_poll(m_engine, &records, &count, &status), FBT_OK);
    std::println("two submits and a poll {:.3f} ms", milliseconds(std::chrono::steady_clock::now() - start).count());
    EXPECT_EQ(count, 0u);
    EXPECT_EQ(status.lag_steps, 2u * slice_steps) << "the poll waited for a slice";
    EXPECT_EQ(status.queued_frames, 2u);
    EXPECT_EQ(fbt_commands_release(m_engine), FBT_OK);
}

TEST_F(RealEngine, RefusedShutdownKeepsTheHandleAndStopsIntake)
{
    for (std::uint64_t update = 0; update < 4; ++update)
    {
        ASSERT_EQ(submit(update), FBT_OK);
    }

    const fbt_command *records = nullptr;
    std::uint32_t count        = 0;
    fbt_poll_status status{};
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(30);
    while (count == 0 && std::chrono::steady_clock::now() < deadline)
    {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
        ASSERT_EQ(fbt_commands_poll(m_engine, &records, &count, &status), FBT_OK);
        if (count > 0)
        {
            std::println("slice wall {:.1f} ms for {} steps", records[0].slice_wall_ms, records[0].slice_steps);
        }

        ASSERT_EQ(fbt_commands_release(m_engine), FBT_OK);
    }

    ASSERT_EQ(count, 1u) << "the second slice is now running";
    EXPECT_EQ(fbt_engine_shutdown(m_engine, 0), FBT_WRONG_STATE);
    fbt_stats stats{};
    EXPECT_EQ(fbt_stats_read(m_engine, &stats), FBT_OK);
    EXPECT_EQ(submit(4), FBT_WRONG_STATE);
    ASSERT_EQ(fbt_engine_shutdown(m_engine, 30000), FBT_OK);
    m_engine = nullptr;
}

TEST_F(RealEngine, FullRingRefusesAFrameAndCountsIt)
{
    for (std::uint64_t update = 0; update < 4; ++update)
    {
        ASSERT_EQ(submit(update), FBT_OK);
    }

    EXPECT_EQ(submit(4), FBT_CAPACITY);
    fbt_stats stats{};
    ASSERT_EQ(fbt_stats_read(m_engine, &stats), FBT_OK);
    EXPECT_EQ(stats.frames_refused, 1u);
    EXPECT_EQ(stats.frames_submitted, 4u);
    EXPECT_EQ(stats.steps_owed, 4u * slice_steps) << "a refused frame owes no steps";
    const fbt_command *records = nullptr;
    std::uint32_t count        = 0;
    fbt_poll_status status{};
    ASSERT_EQ(fbt_commands_poll(m_engine, &records, &count, &status), FBT_OK);
    EXPECT_EQ(status.frames_refused, 1u);
    EXPECT_EQ(fbt_commands_release(m_engine), FBT_OK);

    const fbt_frame_header next{4, 1, 34};
    fbt_observation *writable = nullptr;
    std::uint32_t capacity    = 0;
    EXPECT_EQ(fbt_frame_wait(m_engine, nullptr, &writable, &capacity), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_frame_wait(m_engine, &next, nullptr, &capacity), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_frame_wait(m_engine, &next, &writable, nullptr), FBT_BAD_ARGUMENT);
    ASSERT_EQ(fbt_frame_wait(m_engine, &next, &writable, &capacity), FBT_OK);
    EXPECT_EQ(capacity, 8u);
    EXPECT_NE(writable, nullptr);
    EXPECT_EQ(fbt_frame_wait(m_engine, &next, &writable, &capacity), FBT_WRONG_STATE);
    ASSERT_EQ(fbt_frame_submit(m_engine, 0), FBT_OK);
    ASSERT_EQ(fbt_brains_reset_all(m_engine), FBT_OK);
    ASSERT_EQ(fbt_stats_read(m_engine, &stats), FBT_OK);
    EXPECT_EQ(stats.frames_submitted, 5u);
    EXPECT_EQ(stats.frames_refused, 1u);
    EXPECT_EQ(stats.steps_completed, 4u * slice_steps + 34);
    EXPECT_EQ(stats.steps_owed, stats.steps_completed);
    EXPECT_EQ(stats.commands_dropped, 0u);
}

TEST_F(RealEngine, BrainReleasedMidSliceCommandsNothing)
{
    ASSERT_EQ(submit(0), FBT_OK);
    std::this_thread::sleep_for(std::chrono::milliseconds(20));
    ASSERT_EQ(fbt_brain_release(m_engine, brain_id), FBT_OK);
    const fbt_stats stats = stats_after_one_slice();
    EXPECT_EQ(stats.slices_completed, 1u) << "the slice was already running at the release";
    EXPECT_EQ(stats.commands_published, 0u);
    const fbt_command *records = nullptr;
    std::uint32_t count        = 0;
    fbt_poll_status status{};
    ASSERT_EQ(fbt_commands_poll(m_engine, &records, &count, &status), FBT_OK);
    EXPECT_EQ(count, 0u);
    EXPECT_EQ(fbt_commands_release(m_engine), FBT_OK);
}

TEST_F(RealEngine, KenyonActivityMatchesNetworkAndEndsOnReset)
{
    const auto &graph = fbt::test::data_graph();
    auto wiring       = fbt::looming_wiring(graph).value();
    fbt::Brain reference(graph, 20260903, wiring);

    constexpr auto channels = 512u;
    std::vector<std::int64_t> ids(channels);
    fbt_activity *capture = nullptr;
    EXPECT_EQ(fbt_activity_start(m_engine, 73, channels, ids.data(), &capture), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_activity_start(m_engine, brain_id, 511, ids.data(), &capture), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_activity_start(m_engine, brain_id, 514, ids.data(), &capture), FBT_BAD_ARGUMENT);
    ASSERT_EQ(fbt_activity_start(m_engine, brain_id, channels, ids.data(), &capture), FBT_OK);
    const std::unique_ptr<fbt_activity, decltype(&fbt_activity_free)> owner(capture, fbt_activity_free);

    std::vector<std::uint32_t> counts(channels);
    std::uint64_t step  = 0;
    std::uint32_t steps = 0, missed = 0;
    const auto read = [&] { return fbt_activity_read(capture, counts.data(), channels, &step, &steps, &missed); };

    EXPECT_EQ(read(), FBT_CAPACITY);
    EXPECT_EQ(fbt_activity_read(capture, counts.data(), 12, &step, &steps, &missed), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_activity_read(capture, nullptr, channels, &step, &steps, &missed), FBT_BAD_ARGUMENT);

    constexpr fbt_frame_header header{1, 1, 34};
    fbt_observation *observations = nullptr;
    std::uint32_t capacity        = 0;
    ASSERT_EQ(fbt_frame_begin(m_engine, &header, &observations, &capacity), FBT_OK);
    observations[0]            = {brain_id, body_handle, binding, 0, FBT_OBSERVATION_CREW, {}};
    fbt_experience *experience = nullptr;
    ASSERT_EQ(fbt_frame_experiences(m_engine, &experience), FBT_OK);
    experience[0] = {5, 6, 3, 0, 0};
    ASSERT_EQ(fbt_frame_submit(m_engine, 1), FBT_OK);
    reference.advance({}, 34, {0.0, 0.0, false, {{5, 6}, 3, 0, true}});

    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    fbt_status status   = FBT_CAPACITY;
    while (std::chrono::steady_clock::now() < deadline && (status = read()) == FBT_CAPACITY)
    {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    ASSERT_EQ(status, FBT_OK);
    EXPECT_EQ(step, 34u);
    EXPECT_EQ(steps, 34u);
    EXPECT_EQ(missed, 0u);

    std::uint32_t total = 0;
    for (std::size_t i = 0; i < ids.size(); ++i)
    {
        const auto found = std::ranges::find(graph.body_id, ids[i]);
        ASSERT_NE(found, graph.body_id.end());
        const auto index = static_cast<std::uint32_t>(found - graph.body_id.begin());
        EXPECT_EQ(graph.type_name(index), "KCg-m");
        EXPECT_EQ(graph.side_name(index), i < channels / 2 ? "L" : "R");
        EXPECT_EQ(counts[i], reference.network().spikes(index));
        total += counts[i];
    }

    EXPECT_GT(total, 0u);
    EXPECT_EQ(read(), FBT_CAPACITY);
    ASSERT_EQ(fbt_brain_reset(m_engine, brain_id), FBT_OK);
    EXPECT_EQ(read(), FBT_WRONG_STATE);
}

TEST_F(RealEngine, OnlyTheCurrentProbeCanRead)
{
    std::vector<std::int64_t> ids(2);
    fbt_activity *first = nullptr;
    ASSERT_EQ(fbt_activity_start(m_engine, brain_id, 2, ids.data(), &first), FBT_OK);
    const std::unique_ptr<fbt_activity, decltype(&fbt_activity_free)> owner(first, fbt_activity_free);

    fbt_activity *second = nullptr;
    ASSERT_EQ(fbt_activity_start(m_engine, brain_id, 2, ids.data(), &second), FBT_OK);
    const std::unique_ptr<fbt_activity, decltype(&fbt_activity_free)> replacement(second, fbt_activity_free);

    std::vector<std::uint32_t> counts(2);
    std::uint64_t step  = 0;
    std::uint32_t steps = 0, missed = 0;
    EXPECT_EQ(fbt_activity_read(first, counts.data(), 2, &step, &steps, &missed), FBT_WRONG_STATE);
    ASSERT_EQ(fbt_brain_release(m_engine, brain_id), FBT_OK);
    EXPECT_EQ(fbt_activity_read(second, counts.data(), 2, &step, &steps, &missed), FBT_WRONG_STATE);
}

TEST_F(RealEngine, FullCaptureQueueReportsMissedObservationsWithoutLosingNeuralSteps)
{
    std::vector<std::int64_t> ids(2);
    fbt_activity *capture = nullptr;
    ASSERT_EQ(fbt_activity_start(m_engine, brain_id, 2, ids.data(), &capture), FBT_OK);
    const std::unique_ptr<fbt_activity, decltype(&fbt_activity_free)> owner(capture, fbt_activity_free);

    for (std::uint64_t update = 0; update < 20; ++update)
    {
        const fbt_frame_header header{update, 1, 20};
        fbt_observation *observations = nullptr;
        std::uint32_t capacity        = 0;
        ASSERT_EQ(fbt_frame_wait(m_engine, &header, &observations, &capacity), FBT_OK);
        ASSERT_EQ(fbt_frame_submit(m_engine, 0), FBT_OK);
    }

    const auto stats = stats_after_one_slice();
    EXPECT_EQ(stats.steps_completed, 400u);
    EXPECT_EQ(stats.slices_completed, 20u);

    std::uint64_t step  = 0;
    std::uint32_t steps = 0, missed = 0;
    std::vector<std::uint32_t> counts(2);
    for (std::uint32_t update = 0; update < 16; ++update)
    {
        ASSERT_EQ(fbt_activity_read(capture, counts.data(), 2, &step, &steps, &missed), FBT_OK);
        EXPECT_EQ(step, (update + 1) * 20u);
        EXPECT_EQ(steps, 20u);
        EXPECT_EQ(missed, 4u);
    }

    EXPECT_EQ(fbt_activity_read(capture, counts.data(), 2, &step, &steps, &missed), FBT_CAPACITY);
}

TEST(Correlation, ReportsSilentCellsAsUndefined)
{
    const std::vector<float> samples{1, 2, 4, 8, 8, 6, 2, -6, 11, 11, 11, 11};
    std::vector<float> matrix(9);
    std::uint32_t used = 0;
    ASSERT_EQ(fbt_correlate(FBT_BACKEND_SCALAR, samples.data(), 3, 4, matrix.data(), &used), FBT_OK);
    EXPECT_EQ(used, FBT_BACKEND_SCALAR);
    EXPECT_NEAR(matrix[0], 1.0f, 1e-6f);
    EXPECT_NEAR(matrix[4], 1.0f, 1e-6f);
    EXPECT_NEAR(matrix[1], -1.0f, 1e-6f);
    EXPECT_EQ(matrix[1], matrix[3]);

    for (auto i: {2u, 5u, 6u, 7u, 8u})
    {
        EXPECT_TRUE(std::isnan(matrix[i]));
    }
}

TEST(Correlation, RejectsInvalidWindowsAndUnrecognizedDevices)
{
    std::vector<float> samples{0, 1, 2, 3};
    std::vector<float> matrix(4);
    std::uint32_t used = 0;
    EXPECT_EQ(fbt_correlate(0, samples.data(), 2, 2, matrix.data(), &used), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_correlate(5, samples.data(), 2, 2, matrix.data(), &used), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_correlate(1, samples.data(), 1025, 2, matrix.data(), &used), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_correlate(1, samples.data(), 1, 4097, matrix.data(), &used), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_correlate(1, samples.data(), 1, 1, matrix.data(), &used), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_correlate(1, nullptr, 2, 2, matrix.data(), &used), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_correlate(1, samples.data(), 2, 2, nullptr, &used), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_correlate(1, samples.data(), 2, 2, matrix.data(), nullptr), FBT_BAD_ARGUMENT);
    samples[0] = std::numeric_limits<float>::quiet_NaN();
    EXPECT_EQ(fbt_correlate(1, samples.data(), 2, 2, matrix.data(), &used), FBT_BAD_ARGUMENT);
}
