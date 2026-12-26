#include "real_engine.hpp"

#include <condition_variable>
#include <mutex>
#include <optional>

namespace
{
    std::mutex gate;
    std::condition_variable changed;
    std::optional<std::uint64_t> blocked_update;
    bool paused = false;

    class PauseBeforePublish
    {
    public:
        explicit PauseBeforePublish(std::uint64_t update)
        {
            std::lock_guard lock(gate);
            blocked_update = update;
            paused         = false;
        }

        ~PauseBeforePublish() { resume(); }

        bool reached() const
        {
            std::unique_lock lock(gate);
            return changed.wait_for(lock, std::chrono::seconds(30), [] { return paused; });
        }

        void resume()
        {
            std::lock_guard lock(gate);
            blocked_update.reset();
            changed.notify_all();
        }
    };
}

namespace fbt
{
    void wait_before_publish(std::uint64_t update)
    {
        std::unique_lock lock(gate);
        if (blocked_update != update)
        {
            return;
        }

        paused = true;
        changed.notify_all();
        changed.wait(lock, [] { return !blocked_update; });
    }
}

TEST_F(RealEngine, PerUpdateCallsReturnWhileTheWorkerIsBusy)
{
    PauseBeforePublish pause(0);
    ASSERT_EQ(submit(0), FBT_OK);
    ASSERT_TRUE(pause.reached());

    ASSERT_EQ(submit(1), FBT_OK);
    const fbt_command *records = nullptr;
    std::uint32_t count        = 0;
    fbt_poll_status status{};
    ASSERT_EQ(fbt_commands_poll(m_engine, &records, &count, &status), FBT_OK);

    EXPECT_EQ(count, 0u);
    EXPECT_EQ(status.lag_steps, 2u * slice_steps) << "the poll waited for a slice";
    EXPECT_EQ(status.queued_frames, 2u);
    EXPECT_EQ(fbt_commands_release(m_engine), FBT_OK);
}

TEST_F(RealEngine, RefusedShutdownKeepsTheHandleAndStopsIntake)
{
    PauseBeforePublish pause(1);
    for (std::uint64_t update = 0; update < 4; ++update)
    {
        ASSERT_EQ(submit(update), FBT_OK);
    }

    ASSERT_TRUE(pause.reached());
    const fbt_command *records = nullptr;
    std::uint32_t count        = 0;
    fbt_poll_status status{};
    ASSERT_EQ(fbt_commands_poll(m_engine, &records, &count, &status), FBT_OK);
    ASSERT_EQ(fbt_commands_release(m_engine), FBT_OK);
    ASSERT_EQ(count, 1u);

    EXPECT_EQ(fbt_engine_shutdown(m_engine, 0), FBT_WRONG_STATE);
    fbt_stats stats{};
    EXPECT_EQ(fbt_stats_read(m_engine, &stats), FBT_OK);
    EXPECT_EQ(submit(4), FBT_WRONG_STATE);

    pause.resume();
    ASSERT_EQ(fbt_engine_shutdown(m_engine, 30000), FBT_OK);
    m_engine = nullptr;
}

TEST_F(RealEngine, FullRingRefusesAFrameAndCountsIt)
{
    PauseBeforePublish pause(0);
    for (std::uint64_t update = 0; update < 4; ++update)
    {
        ASSERT_EQ(submit(update), FBT_OK);
    }

    ASSERT_TRUE(pause.reached());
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

    const fbt_frame_header next{4, 1, 36};
    const fbt_frame_header uneven{4, 1, 34};
    fbt_observation *writable = nullptr;
    std::uint32_t capacity    = 0;
    EXPECT_EQ(fbt_frame_wait(m_engine, nullptr, &writable, &capacity), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_frame_wait(m_engine, &uneven, &writable, &capacity), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_frame_wait(m_engine, &next, nullptr, &capacity), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_frame_wait(m_engine, &next, &writable, nullptr), FBT_BAD_ARGUMENT);

    pause.resume();
    ASSERT_EQ(fbt_frame_wait(m_engine, &next, &writable, &capacity), FBT_OK);
    EXPECT_EQ(capacity, 8u);
    EXPECT_NE(writable, nullptr);
    EXPECT_EQ(fbt_frame_wait(m_engine, &next, &writable, &capacity), FBT_WRONG_STATE);
    ASSERT_EQ(fbt_frame_submit(m_engine, 0), FBT_OK);

    ASSERT_EQ(fbt_brains_reset_all(m_engine), FBT_OK);
    ASSERT_EQ(fbt_stats_read(m_engine, &stats), FBT_OK);
    EXPECT_EQ(stats.frames_submitted, 5u);
    EXPECT_EQ(stats.frames_refused, 1u);
    EXPECT_EQ(stats.steps_completed, 4u * slice_steps + 36);
    EXPECT_EQ(stats.steps_owed, stats.steps_completed);
    EXPECT_EQ(stats.commands_dropped, 0u);
}

TEST_F(RealEngine, BrainReleasedMidSliceCommandsNothing)
{
    PauseBeforePublish pause(0);
    ASSERT_EQ(submit(0), FBT_OK);
    ASSERT_TRUE(pause.reached());
    ASSERT_EQ(fbt_brain_release(m_engine, brain_id), FBT_OK);
    pause.resume();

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
